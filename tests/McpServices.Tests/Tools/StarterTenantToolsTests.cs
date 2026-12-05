using System.Net;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Identity.v3;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#9570: <c>create_tenant starter=true</c> leaves a new tenant app-ready in one call (create, administrator,
///     Communication, AI Services, System.Ai.Starter), reports every step, refuses a client-credentials caller before it
///     creates anything, and completes the remaining steps on a second call without repeating finished ones.
/// </summary>
public class StarterTenantToolsTests : ToolTestBase
{
    private const string Child = "starter1";
    private const string Database = "starter1_db";

    private readonly List<TenantDto> _children = [];
    private readonly List<BlueprintInstallationDto> _installations = [];
    private TenantFeaturesStatusDto _features = Status(false, false);
    private readonly Dictionary<string, string?> _readyMissing = [];
    private int _readyProbes;

    // AB#8452: the platform (AB#9578) enables Communication and AI when the starter is installed; the controller then
    // deploys the default site and adapter after _controllerDeploysAfterReads reads of the sites (null = never).
    private bool _platformEnables = true;
    private int? _controllerDeploysAfterReads = 1;
    private TenantFeaturesStatusDto? _featuresAtInstall;
    private List<StarterDefaultsEntity> _sites = [];
    private List<StarterDefaultsEntity> _adapters = [];
    private int _siteReads;

    // The tenant shape the controller's rule looks at (Kassandra round 1, finding 2).
    private bool _siteIsCloud = true;
    private int _otherWorkloads;
    private int _freshSiteCount = 1;
    private int _freshAdapterState = Undeployed;

    // The platform enables Communication (and AI) only after this many feature reads after the install (0 = at once),
    // and AI only after this many further reads.
    private int _platformEnableAfterReads;
    private int _aiEnableAfterReads;
    private bool _platformEnablePending;
    private int _aiPendingReads = -1;

    // AB#10080: the call budget runs on this clock; the platform calls advance it by these durations.
    private readonly ManualClock _clock = new();
    private TimeSpan _createTakes = TimeSpan.Zero;
    private TimeSpan _installTakes = TimeSpan.Zero;
    private TimeSpan _featureReadTakes = TimeSpan.Zero;
    private TimeSpan _siteReadTakes = TimeSpan.Zero;
    private int _featureReads;

    public StarterTenantToolsTests()
    {
        StarterTenantSequence.Clock = _clock;
        StarterTenantSequence.CallBudget = TimeSpan.FromSeconds(35);
        StarterTenantSequence.StepReserve = TimeSpan.FromSeconds(10);
        StarterTenantSequence.InstallReserve = TimeSpan.FromSeconds(20);
        StarterTenantSequence.DeployReserve = TimeSpan.FromSeconds(5);
        StarterTenantSequence.PlatformEnableGrace = TimeSpan.FromSeconds(45);
        StarterTenantSequence.ControllerDeployGrace = TimeSpan.FromSeconds(60);
        StarterTenantSequence.StarterSetupWindow = TimeSpan.FromMinutes(5);
        StarterTenantSequence.ProvisionHardLimit = TimeSpan.FromSeconds(40);
        StarterTenantSequence.RetryDelay = TimeSpan.Zero;
        StarterTenantSequence.WaitDelay = TimeSpan.Zero;
        StarterTenantSequence.EnableWaitAttempts = 3;
        StarterTenantSequence.DeployWaitAttempts = 3;
        StarterTenantSequence.ReadyProbe = (_, tenant) =>
        {
            _readyProbes++;
            return Task.FromResult(_readyMissing.TryGetValue(tenant, out var m) ? m : null);
        };
        GivenAuthenticated();
        // The steps in the child address it by its id (the base resolver maps everything to the home tenant).
        MockTenantResolution.Setup(t => t.ResolveTenantId(Child)).Returns(Child);

        MockAssetClient.Setup(c => c.GetTenantsAsync()).ReturnsAsync(() => _children.ToArray());
        // AB#10080: like the platform, a new tenant carries its five base blueprints before any caller acts.
        MockAssetClient.Setup(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string id, string db) =>
            {
                _clock.Advance(_createTakes);
                _children.Add(new TenantDto { TenantId = id, Database = db });
                GivenBaseBlueprints();
            })
            .Returns(Task.CompletedTask);
        MockAssetClient.Setup(c => c.GetTenantFeaturesStatusAsync()).ReturnsAsync(() =>
        {
            _featureReads++;
            _clock.Advance(_featureReadTakes);
            if (_platformEnablePending && _platformEnableAfterReads-- <= 0)
            {
                _platformEnablePending = false;
                if (_features.Communication?.TenantEnabled != true)
                {
                    PlatformEnables();
                }
            }

            if (_aiPendingReads >= 0 && _aiPendingReads-- == 0)
            {
                _features = Status(true, true);
            }

            return _features;
        });
        MockCommunicationClient.Setup(c => c.EnableAsync(Child))
            .Callback(() =>
            {
                _features = Status(true, _features.AiServices?.TenantEnabled == true);
                GivenFreshDefaults();
            })
            .Returns(Task.CompletedTask);
        StarterTenantSequence.DefaultsProbe = (_, _, _) => Task.FromResult(ReadDefaults());
        _ = CkMethods; // the deploy calls of deploy_defaults succeed
        MockAiClient.Setup(c => c.EnableAsync(Child))
            .Callback(() => _features = Status(_features.Communication?.TenantEnabled == true, true))
            .Returns(Task.CompletedTask);
        MockAssetClient.Setup(c => c.ListBlueprintInstallationsAsync(Child)).ReturnsAsync(() => _installations.ToList());
        MockAssetClient.Setup(c => c.ListBlueprintsAsync(It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new BlueprintCatalogListResponseDto
            {
                Items =
                [
                    new BlueprintCatalogItemDto { Id = "a", Name = "System.Ai.Starter", Version = "1.0.0" },
                    new BlueprintCatalogItemDto { Id = "b", Name = "System.Ai.Starter", Version = "1.2.0" },
                    new BlueprintCatalogItemDto { Id = "c", Name = "System.Ai.Starter.Extra", Version = "9.0.0" },
                    new BlueprintCatalogItemDto { Id = "d", Name = "System.Ai.Builder", Version = "1.1.8" }
                ],
                TotalCount = 4
            });
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), false))
            .Callback((string _, string id, bool _) =>
            {
                _clock.Advance(_installTakes);
                _featuresAtInstall = _features;
                if (_platformEnables && _features.Communication?.TenantEnabled != true)
                {
                    if (_platformEnableAfterReads > 0)
                    {
                        _platformEnablePending = true;
                    }
                    else
                    {
                        PlatformEnables();
                    }
                }

                _installations.Add(new BlueprintInstallationDto
                {
                    BlueprintId = id, InstalledAt = _clock.GetUtcNow().UtcDateTime
                });
                _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Ai.Builder-1.1.8", IsDependency = true });
            })
            .ReturnsAsync((string tenant, string id, bool _) => new BlueprintApplyResultDto
            {
                Success = true, TenantId = tenant, BlueprintId = id, ApplicationMode = "Install", ArchiveActivations = []
            });
    }

    /// <summary>A clock that moves only when a test (or a fake platform call) advances it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private bool _platformEnabledCommunication;

    /// <summary>The five blueprints the platform's services apply to every new child tenant (AB#10080).</summary>
    private static readonly string[] BaseBlueprints =
    [
        "System.UI.TenantCockpit-1.4.0", "System.UI.EntityForms-1.1.0", "System.TenantMode-1.0.0",
        "System.Notification.Bootstrap-1.0.0", "System.Identity.Bootstrap-1.0.0"
    ];

    private void GivenBaseBlueprints() =>
        _installations.AddRange(BaseBlueprints.Select(id => new BlueprintInstallationDto { BlueprintId = id }));

    // AB#10080: a stateful session store and the refresh grant, for the token tests.
    private McpSessionTokens? _session;
    private readonly Mock<ISessionTokenRefresher> _refresher = new();

    private string SessionToken(DateTime expiresAtUtc) =>
        TestJwt.CreateFull(DefaultTenantId, DefaultCallerSubjectId, null, expiresAtUtc, DefaultCallerRole);

    /// <summary>The session store holds a token (with or without refresh token); a refresh grant answers a 1 h token.</summary>
    private void GivenSession(DateTime expiresAtUtc, string? refreshToken)
    {
        _session = new McpSessionTokens
        {
            AccessToken = SessionToken(expiresAtUtc), RefreshToken = refreshToken, ExpiresAtUtc = expiresAtUtc
        };
        MockTokenStore.Setup(s => s.GetTokens(It.IsAny<string>())).Returns(() => _session);
        MockTokenStore.Setup(s => s.SetTokens(It.IsAny<string>(), It.IsAny<McpSessionTokens>()))
            .Callback((string _, McpSessionTokens t) => _session = t);
        MockTokenStore.Setup(s => s.RemoveTokens(It.IsAny<string>())).Callback(() => _session = null);
        _refresher.Setup(r => r.RefreshAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new McpSessionTokens
            {
                AccessToken = SessionToken(DateTime.UtcNow.AddHours(1)),
                RefreshToken = "rotated",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
        TestServiceProvider.RegisterService(_refresher.Object);
    }

    /// <summary>The caller has no token for the child until it is provisioned (the first exchanges fail).</summary>
    private void GivenNoAccessUntilProvisioned()
    {
        var provisioned = false;
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string subjectToken, string _, CancellationToken _) =>
            {
                // Only a provisioning request that succeeded gives access (Kassandra round 1, finding 4).
                provisioned |= ProvisionCalls > ProvisionFailures;
                return provisioned
                    ? new McpSessionTokens { AccessToken = subjectToken, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) }
                    : null;
            });
    }

    /// <summary>How many provisioning requests are refused before one succeeds (int.MaxValue: all).</summary>
    private int ProvisionFailures { get; set; }

    private static readonly Dictionary<string, string> TokenExpiredReason = new() { ["reason"] = "token-expired" };

    private int ProvisionCalls => CkMethods.OperationNames.Count(n => n != null && n.Contains("ProvisionCurrentUser"));

    private const string SiteId = "6a0000000000000000000001";
    private const string AdapterRtId = "6a0000000000000000000002";

    private const int Undeployed = 0;
    private const int Pending = 1;
    private const int Deployed = 2;

    private static StarterDefaultsEntity Site(int state, string id = SiteId) => new(id, "default-site", state);

    private static StarterDefaultsEntity Adapter(int state) => new(AdapterRtId, "mesh-adapter", state);

    /// <summary>The platform (AB#9578) enables Communication and AI for the starter; EnableCommunication creates the defaults.</summary>
    private void PlatformEnables()
    {
        _features = Status(true, _aiEnableAfterReads == 0);
        if (_aiEnableAfterReads > 0)
        {
            _aiPendingReads = _aiEnableAfterReads;
        }

        _platformEnabledCommunication = true;
        GivenFreshDefaults();
    }

    /// <summary>What EnableCommunication creates for a fresh tenant: one Cloud site with one adapter, both Undeployed.</summary>
    private void GivenFreshDefaults()
    {
        _sites = Enumerable.Range(0, _freshSiteCount).Select(i => Site(Undeployed, $"6a00000000000000000000a{i}")).ToList();
        _sites[0] = Site(Undeployed);
        _adapters = [Adapter(_freshAdapterState)];
    }

    /// <summary>
    ///     The tenant repository's view (StarterDefaults): the controller deploys after _controllerDeploysAfterReads reads
    ///     when the platform enabled Communication; a deploy call of deploy_defaults marks the site or adapter Deployed.
    /// </summary>
    private StarterDefaultsState ReadDefaults()
    {
        _clock.Advance(_siteReadTakes);
        if (++_siteReads > _controllerDeploysAfterReads && _platformEnabledCommunication && IsFresh())
        {
            _sites = [Site(Deployed)];
            _adapters = [Adapter(Deployed)];
        }

        if (_sites.Count == 1 && _sites[0].IsUndeployed && DeployCalls.Contains("SystemCommunicationDeploymentSiteDeploy"))
        {
            _sites = [Site(Deployed)];
        }

        if (_adapters.Count == 1 && _adapters[0].IsUndeployed && DeployCalls.Contains("SystemCommunicationAdapterDeploy"))
        {
            _adapters = [Adapter(Deployed)];
        }

        var site = _sites.Count == 1 ? _sites[0] : null;
        var workloads = site == null ? 0 : _adapters.Count + _otherWorkloads;
        var adapter = workloads == 1 && _adapters.Count == 1 ? _adapters[0] : null;
        return new StarterDefaultsState(_sites.Count, site, site != null && _siteIsCloud, workloads, adapter);
    }

    private bool IsFresh() => _sites.Count == 1 && _siteIsCloud && _otherWorkloads == 0 && _adapters.Count == 1;

    private IEnumerable<string?> DeployCalls =>
        CkMethods.OperationNames.Where(n => n is "SystemCommunicationDeploymentSiteDeploy" or "SystemCommunicationAdapterDeploy");

    private static TenantFeaturesStatusDto Status(bool communication, bool ai) => new()
    {
        AiServices = new TenantFeatureStatusDto { TenantEnabled = ai },
        Communication = new TenantFeatureStatusDto { TenantEnabled = communication },
        Reporting = new TenantFeatureStatusDto { TenantEnabled = false },
        StreamData = new StreamDataFeatureStatusDto { InstanceEnabled = true, TenantEnabled = false }
    };

    private Task<CreateTenantResponse> CreateStarter(string? blueprintId = null, bool scratch = false,
        CancellationToken? cancellationToken = null) =>
        TenantManagementTools.CreateTenant(MockServer.Object, Child, Database, scratch: scratch, starter: true,
            starterBlueprintId: blueprintId, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken);

    private static IEnumerable<string> Outcomes(CreateTenantResponse r) => r.StarterSteps.Select(s => $"{s.Step}={s.Outcome}");

    /// <summary>
    ///     AB#8452 platform path: the starter goes in first, while Communication is still off, so the platform enables
    ///     Communication and AI for it (AB#9578) and the controller deploys the default site and adapter; the sequence
    ///     enables nothing and deploys nothing itself.
    /// </summary>
    [Fact]
    public async Task Starter_InstallsTheStarterFirst_AndLetsThePlatformEnableAndDeploy()
    {
        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.FailedStep.Should().BeNull();
        Outcomes(result).Should().Equal("create_tenant=done", "provision_admin=skipped", "install_blueprint=done",
            "enable_communication=done", "deploy_defaults=skipped", "enable_ai=done", "default_spend_cap=skipped",
            "verify_ready=done");
        _featuresAtInstall!.Communication!.TenantEnabled.Should().BeFalse("the platform only deploys for a tenant " +
                                                                           "whose Communication it enabled itself");
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("already deployed by the platform");
        MockAssetClient.Verify(c => c.CreateTenantAsync(Child, Database), Times.Once);
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        DeployCalls.Should().BeEmpty();
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, "System.Ai.Starter-1.2.0", false), Times.Once);
        // The parent is no system tenant, so no cap: the message says what is still closed (finding 3).
        result.Message.Should().Contain("NOT app-ready for LLM use").And.Contain("set_ai_spend_cap")
            .And.Contain("adapter 'mesh-adapter' Deployed");
        result.StarterSteps.Single(s => s.Step == "verify_ready").Detail.Should().Contain("builder-agent-client")
            .And.Contain("LLM cap: none");
    }

    /// <summary>
    ///     AB#8452 fallback path (Odin's condition): the platform does not enable within the wait, so the sequence enables
    ///     Communication and AI itself - the controller then deploys nothing, so deploy_defaults deploys the site and the
    ///     adapter.
    /// </summary>
    [Fact]
    public async Task Starter_PlatformDoesNotEnable_FallbackEnablesBoth_AndDeploysSiteAndAdapter()
    {
        _platformEnables = false;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().Equal("create_tenant=done", "provision_admin=skipped", "install_blueprint=done",
            "enable_communication=done", "deploy_defaults=done", "enable_ai=done", "default_spend_cap=skipped",
            "verify_ready=done");
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("fallback");
        result.StarterSteps.Single(s => s.Step == "enable_ai").Detail.Should().Contain("enabled by this call");
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should()
            .Contain("site 'default-site'").And.Contain("adapter 'mesh-adapter'");
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Once);
        MockAiClient.Verify(c => c.EnableAsync(Child), Times.Once);
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
        CkMethods.RtIdOf("SystemCommunicationDeploymentSiteDeploy").Should().Be(SiteId);
        CkMethods.RtIdOf("SystemCommunicationAdapterDeploy").Should().Be(AdapterRtId);
    }

    /// <summary>
    ///     AB#8452: the platform enabled Communication but the controller did not deploy within the wait; deploy_defaults
    ///     deploys what is still Undeployed (idempotent: only Undeployed, nothing undeployed).
    /// </summary>
    [Fact]
    public async Task Starter_PlatformEnablesButDoesNotDeploy_DeployDefaultsDeploysAfterTheWait()
    {
        _controllerDeploysAfterReads = null;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Outcome.Should().Be("done");
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("had not deployed them");
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        _siteReads.Should().Be(1 + StarterTenantSequence.DeployWaitAttempts + 1,
            "deploy_defaults reads once and then waits DeployWaitAttempts reads; verify_ready reads once");
    }

    /// <summary>AB#8452: an adapter the controller left Pending is not deployed again; only the Undeployed site is.</summary>
    [Fact]
    public async Task Starter_DeployDefaults_DeploysOnlyWhatIsUndeployed()
    {
        _platformEnables = false;
        _freshAdapterState = Pending;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy");
    }

    /// <summary>
    ///     Finding 1: an existing tenant that no starter call created (blueprints of its own, Communication on, sites) is
    ///     not resumed: create_tenant fails with "exists" and nothing in the tenant is touched.
    /// </summary>
    [Fact]
    public async Task Starter_ExistingForeignTenant_FailsWithExists_AndChangesNothing()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = "other_db" });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "Samples.PipelineBasics-2.0.0" });
        _features = Status(true, false);
        GivenFreshDefaults();

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("exists").And.Contain("not a starter tenant")
            .And.NotContain("again for the same tenant", "AB#10080: a refused tenant cannot be resumed");
        result.Database.Should().Be("other_db", "the skip path reports the existing tenant's database");
        Outcomes(result).Should().Equal("create_tenant=failed", "provision_admin=notRun", "install_blueprint=notRun",
            "enable_communication=notRun", "deploy_defaults=notRun", "enable_ai=notRun", "default_spend_cap=notRun",
            "verify_ready=notRun");
        AssertNothingChanged();
    }

    /// <summary>
    ///     Finding 1, the parked tenant: disable_communication keeps the sites (Undeployed) and turns Communication off, so
    ///     the tenant looks fresh. Without a starter it has installations; with a starter its sites are parked. Both are
    ///     refused, so neither the platform enable nor deploy_defaults deploys its pod again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Starter_ParkedTenant_IsNotResumed(bool starterInstalled)
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = starterInstalled ? "System.Ai.Starter-1.2.0" : "Locations.Austria-1.3.0"
        });
        _features = Status(false, false);
        GivenFreshDefaults();

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("exists");
        if (starterInstalled)
        {
            result.ErrorMessage.Should().Contain("parked");
        }

        AssertNothingChanged();
    }

    /// <summary>
    ///     AB#10256 (test-2, tenant ab6062ac8): the resume came 2 s after the starter install; the platform's enable had
    ///     already created the default site (Undeployed) but the tenant's features still showed Communication off. That is
    ///     the starter's normal setup window, not a parked tenant: the resume goes on, waits for the platform's enable and
    ///     never enables Communication itself.
    /// </summary>
    [Fact]
    public async Task Starter_ResumeWhileTheDefaultSiteIsAheadOfCommunication_ContinuesAndWaitsForThePlatform()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = "System.Ai.Starter-1.2.0", InstalledAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-2)
        });
        _features = Status(false, false);
        GivenFreshDefaults();
        _platformEnablePending = true;
        _platformEnableAfterReads = 2;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped",
            "install_blueprint=skipped", "enable_communication=done"]);
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    ///     AB#10256: the setup window is bounded. The same shape (starter installed, Undeployed site, Communication off)
    ///     long after the install is a tenant parked with disable_communication and stays refused; one second inside the
    ///     window it is resumed.
    /// </summary>
    [Theory]
    [InlineData(299, true)]
    [InlineData(301, false)]
    [InlineData(3 * 24 * 3600, false)]
    public async Task Starter_SiteWithCommunicationOff_IsResumedOnlyInsideTheSetupWindow(int secondsSinceInstall,
        bool resumed)
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = "System.Ai.Starter-1.2.0",
            InstalledAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-secondsSinceInstall)
        });
        _features = Status(false, false);
        GivenFreshDefaults();

        var result = await CreateStarter();

        if (resumed)
        {
            result.StarterSteps.Single(s => s.Step == "create_tenant").Outcome.Should().Be("skipped");
            result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        }
        else
        {
            result.FailedStep.Should().Be("create_tenant");
            result.ErrorMessage.Should().Contain("parked");
            AssertNothingChanged();
        }
    }

    /// <summary>
    ///     AB#10256 review: the setup window covers only the fresh tenant's single default site; two sites with
    ///     Communication off stay refused as parked, also right after the install.
    /// </summary>
    [Fact]
    public async Task Starter_TwoSitesWithCommunicationOff_InsideTheWindow_StaysRefused()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = "System.Ai.Starter-1.2.0", InstalledAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-2)
        });
        _features = Status(false, false);
        _freshSiteCount = 2;
        GivenFreshDefaults();

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("parked");
        AssertNothingChanged();
    }

    /// <summary>
    ///     AB#10256: a site the controller already rolls out (Pending or Deployed) while Communication still reads off was
    ///     never parked - disable_communication leaves its sites Undeployed - so the resume goes on even without a usable
    ///     install time.
    /// </summary>
    [Theory]
    [InlineData(Pending)]
    [InlineData(Deployed)]
    public async Task Starter_SiteRollingOutWhileCommunicationReadsOff_IsResumed(int siteState)
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Ai.Starter-1.2.0" });
        _features = Status(false, false);
        GivenFreshDefaults();
        _sites = [Site(siteState)];

        var result = await CreateStarter();

        result.StarterSteps.Single(s => s.Step == "create_tenant").Outcome.Should().Be("skipped");
    }

    /// <summary>Finding 1: the caller does not reach an existing tenant - it is never provisioned into it.</summary>
    [Fact]
    public async Task Starter_ExistingTenantWithoutAccess_FailsWithExists_WithoutProvisioning()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((McpSessionTokens?)null);

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("no access").And.Contain("provision_current_user_as_admin with targetTenantId",
            "a first call that failed at provision_admin leaves a tenant only the caller's provisioning can resume");
        CkMethods.OperationNames.Should().NotContain(n => n != null && n.Contains("ProvisionCurrentUser"));
        AssertNothingChanged();
    }

    /// <summary>
    ///     Finding 1: an existing tenant with no installation and no site is what a first starter call leaves when it
    ///     stopped before the install - it is resumed and completed.
    /// </summary>
    [Fact]
    public async Task Starter_ExistingEmptyTenant_IsResumed()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
        result.StarterSteps[0].Detail.Should().Contain("resumed");
    }

    /// <summary>
    ///     Finding 3 / AB#10080 (Kassandra round 1, finding 1): a resumed starter tenant whose Communication is on but
    ///     whose site and adapter are still Undeployed (an earlier deploy_defaults failed, or the platform's enable landed
    ///     between two calls and the controller did not deploy). Communication came after the starter, so deploy_defaults
    ///     takes the platform path; the controller's time is over (no install time recorded), so it deploys them.
    /// </summary>
    [Fact]
    public async Task Starter_ResumedWithUndeployedDefaults_DeploysThemOnThePlatformPath()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Ai.Starter-1.2.0" });
        _features = Status(true, true);
        GivenFreshDefaults();

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().Equal("create_tenant=skipped", "provision_admin=skipped", "install_blueprint=skipped",
            "enable_communication=skipped", "deploy_defaults=done", "enable_ai=skipped", "default_spend_cap=skipped",
            "verify_ready=done");
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("a resumed starter tenant");
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    ///     A tenant whose Communication was on before the starter install (the starter goes in now) keeps its sites as
    ///     they are: deploy_defaults is skipped.
    /// </summary>
    [Fact]
    public async Task Starter_CommunicationOnBeforeTheStarterInstall_DeployDefaultsLeavesTheSitesAlone()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _features = Status(true, false);

        var result = await CreateStarter();

        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done",
            "enable_communication=skipped", "deploy_defaults=skipped"]);
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("before the starter install");
        DeployCalls.Should().BeEmpty();
    }

    /// <summary>
    ///     Round 2, finding 1: a failed starter install may leave its dependency (System.Ai.Builder) recorded; a tenant with
    ///     dependencies only and no site is still the tenant of an earlier starter call and is resumed.
    /// </summary>
    [Fact]
    public async Task Starter_ExistingTenantWithOnlyADependencyLeft_IsResumed()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Ai.Builder-1.2.1", IsDependency = true });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
    }

    /// <summary>
    ///     Round 2, finding 5: a retry right after a cancelled call (Starter installed, the platform's enable still in
    ///     flight, Communication still off) waits for the platform instead of racing it with its own enable.
    /// </summary>
    [Fact]
    public async Task Starter_RetryWhileThePlatformEnableIsInFlight_WaitsForThePlatform()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = "System.Ai.Starter-1.2.0", InstalledAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-5)
        });
        _platformEnablePending = true;
        _platformEnableAfterReads = 2;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped",
            "install_blueprint=skipped", "enable_communication=done"]);
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
    }

    /// <summary>
    ///     Round 1 finding 6 / round 2 finding 5: the platform enables only after the wait is over, while the fallback has
    ///     already enabled Communication. Communication is enabled once, and site and adapter are deployed once each.
    /// </summary>
    [Fact]
    public async Task Starter_PlatformEnableLandsAfterTheFallback_NothingIsEnabledOrDeployedTwice()
    {
        _platformEnableAfterReads = StarterTenantSequence.EnableWaitAttempts + 2;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("fallback");
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Once);
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
    }

    /// <summary>Round 2, finding 4: only Pending or Deployed site and adapter count as ready.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(null)]
    public async Task Starter_AdapterNotPendingOrDeployed_FailsAtVerifyReady(int? adapterState)
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Ai.Starter-1.2.0" });
        _features = Status(true, true);
        _sites = [Site(Deployed)];
        _adapters = [new StarterDefaultsEntity(AdapterRtId, "mesh-adapter", adapterState)];

        var result = await CreateStarter();

        result.FailedStep.Should().Be("verify_ready");
        result.ErrorMessage.Should().Contain("by hand").And.NotContain("app-ready");
    }

    /// <summary>
    ///     Round 2, finding 2: an HTTP client timeout (a TaskCanceledException without a cancelled request) still ends as a
    ///     failed step with the step list and the tenant id, not as a bare error.
    /// </summary>
    [Fact]
    public async Task Starter_CallTimesOut_FailsTheStep_WithTheStepList()
    {
        MockAssetClient.Setup(c => c.ListBlueprintInstallationsAsync(Child))
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("install_blueprint");
        result.ErrorMessage.Should().Contain("timed out");
        result.CreatedTenantId.Should().Be(Child);
        Outcomes(result).Should().ContainInConsecutiveOrder("install_blueprint=failed", "enable_communication=notRun");
    }

    /// <summary>
    ///     AB#10080 F1: identity refuses the provisioning as token-expired although the local clock holds the stored token
    ///     valid - the sequence refreshes the session token once, retries at once and completes; no 15 retries with the
    ///     same token.
    /// </summary>
    [Fact]
    public async Task Starter_TokenExpiredAtProvisioning_RefreshesTheSessionToken_AndContinues()
    {
        GivenSession(DateTime.UtcNow.AddMinutes(30), "refresh-1");
        GivenNoAccessUntilProvisioned();
        var refused = _session!.AccessToken;
        ProvisionFailures = 1;
        CkMethods.FailsFirstThenSucceeds(1, "METHOD_FORBIDDEN", "Forbidden", TokenExpiredReason,
            new RtAdminProvisioningResultRecordDto { SourceTenantId = DefaultTenantId, Outcome = "created" });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=done", "provision_admin=done", "install_blueprint=done"]);
        _refresher.Verify(r => r.RefreshAsync("refresh-1", It.IsAny<CancellationToken>()), Times.Once);
        ProvisionCalls.Should().Be(2, "one refused attempt, then one with the refreshed token");
        _session!.AccessToken.Should().NotBe(refused);
    }

    /// <summary>
    ///     AB#10080 F1: a token-expired refusal that cannot be refreshed (no refresh token: the token came with the request)
    ///     fails provision_admin at once with a re-login message and says how to resume.
    /// </summary>
    [Fact]
    public async Task Starter_TokenExpiredAtProvisioning_NotRefreshable_FailsAtOnce_WithReLogin()
    {
        GivenSession(DateTime.UtcNow.AddMinutes(30), refreshToken: null);
        GivenNoAccessUntilProvisioned();
        ProvisionFailures = int.MaxValue;
        CkMethods.Fails("METHOD_FORBIDDEN", "Forbidden", TokenExpiredReason);

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("provision_admin");
        ProvisionCalls.Should().Be(1, "a retry with the same expired token cannot succeed");
        result.ErrorMessage.Should().Contain("expired").And.Contain("cannot refresh").And.Contain("Re-authenticate")
            .And.Contain("provision_current_user_as_admin");
        _refresher.Verify(r => r.RefreshAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>AB#10080 F1: still refused after one refresh (clock skew) - fails at once, no refresh loop.</summary>
    [Fact]
    public async Task Starter_TokenStillExpiredAfterARefresh_FailsAtOnce_AfterOneRefresh()
    {
        GivenSession(DateTime.UtcNow.AddMinutes(30), "refresh-1");
        GivenNoAccessUntilProvisioned();
        ProvisionFailures = int.MaxValue;
        CkMethods.Fails("METHOD_FORBIDDEN", "Forbidden", TokenExpiredReason);

        var result = await CreateStarter();

        result.FailedStep.Should().Be("provision_admin");
        result.ErrorMessage.Should().Contain("still refused after a refresh");
        ProvisionCalls.Should().Be(2);
        _refresher.Verify(r => r.RefreshAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 F1: a stored session token that expires within the margin is refreshed before anything is created,
    ///     so it cannot expire on the way to provision_admin.
    /// </summary>
    [Fact]
    public async Task Starter_SessionTokenExpiringSoon_IsRefreshedBeforeAnythingIsCreated()
    {
        GivenSession(DateTime.UtcNow.AddSeconds(70), "refresh-1");

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        _refresher.Verify(r => r.RefreshAsync("refresh-1", It.IsAny<CancellationToken>()), Times.Once);
        JwtClaimReader.TryReadExpiry(_session!.AccessToken).Should().BeAfter(DateTime.UtcNow.AddMinutes(30));
    }

    /// <summary>
    ///     AB#10080 F1: a token the server cannot refresh that expires within the margin is refused before anything is
    ///     created - no tenant is left behind at provision_admin.
    /// </summary>
    [Fact]
    public async Task Starter_UnrefreshableTokenExpiringSoon_IsRefusedBeforeAnythingIsCreated()
    {
        GivenSession(DateTime.UtcNow.AddSeconds(70), refreshToken: null);

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Nothing was created").And.Contain("Re-authenticate");
        result.StarterSteps.Should().BeEmpty();
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    ///     AB#10080 F2: a first call that stopped at provision_admin leaves a tenant with only the platform's five base
    ///     blueprints and no site. After provision_current_user_as_admin the second call resumes: it skips create and
    ///     provision and runs install_blueprint and every later step.
    /// </summary>
    [Fact]
    public async Task Starter_ResumeAfterAStopAtProvisionAdmin_SkipsCreateAndProvision_AndCompletes()
    {
        GivenSession(DateTime.UtcNow.AddMinutes(30), refreshToken: null);
        GivenNoAccessUntilProvisioned();
        ProvisionFailures = int.MaxValue;
        CkMethods.Fails("METHOD_FORBIDDEN", "Forbidden", TokenExpiredReason);

        var first = await CreateStarter();
        first.FailedStep.Should().Be("provision_admin");
        _installations.Select(i => i.BlueprintId).Should().BeEquivalentTo(BaseBlueprints);

        // provision_current_user_as_admin by the caller: from now on the exchange for the child works.
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string subjectToken, string _, CancellationToken _) =>
                new McpSessionTokens { AccessToken = subjectToken, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) });

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
        Outcomes(second).Should().NotContain(o => o.EndsWith("=failed") || o.EndsWith("=notRun"));
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>AB#10080 F2: the install failed on the first call; the second call resumes and installs once more.</summary>
    [Fact]
    public async Task Starter_ResumeAfterAFailedInstall_InstallsTheStarter_AndCompletes()
    {
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), false))
            .ThrowsAsync(new InvalidOperationException("catalog unreachable"));

        var first = await CreateStarter();
        first.FailedStep.Should().Be("install_blueprint");
        first.ErrorMessage.Should().Contain("Call create_tenant with starter=true again");

        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), false))
            .Callback((string _, string id, bool _) =>
            {
                PlatformEnables();
                _installations.Add(new BlueprintInstallationDto { BlueprintId = id });
            })
            .ReturnsAsync((string tenant, string id, bool _) => new BlueprintApplyResultDto
            {
                Success = true, TenantId = tenant, BlueprintId = id, ApplicationMode = "Install", ArchiveActivations = []
            });

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 F2, no double install: the starter went in but the call stopped right after it (a timeout); the second
    ///     call resumes, skips install_blueprint and installs nothing again.
    /// </summary>
    [Fact]
    public async Task Starter_ResumeAfterAStopRightAfterTheInstall_DoesNotInstallTwice()
    {
        var reads = 0;
        MockAssetClient.Setup(c => c.GetTenantFeaturesStatusAsync()).ReturnsAsync(() =>
            ++reads == 2 ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") : _features);

        var first = await CreateStarter();
        first.FailedStep.Should().Be("enable_communication");

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=skipped"]);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 F2: the base blueprints alone do not make a tenant resumable - a tenant with one more blueprint is still
    ///     refused, names it, and promises no resume.
    /// </summary>
    [Fact]
    public async Task Starter_ExistingTenantWithBaseBlueprintsAndAnotherBlueprint_IsRefused()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        GivenBaseBlueprints();
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "Samples.PipelineBasics-2.0.0" });

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("1 blueprint installation(s) besides the platform's base blueprints")
            .And.Contain("Samples.PipelineBasics-2.0.0")
            .And.NotContain("again for the same tenant", "a refused tenant cannot be resumed");
        AssertNothingChanged();
    }

    /// <summary>AB#10080 F2: a base blueprint name used as a prefix (System.UI.TenantCockpitExtra) is not a base blueprint.</summary>
    [Fact]
    public async Task Starter_ExistingTenantWithALookAlikeOfABaseBlueprint_IsRefused()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.UI.TenantCockpitExtra-1.0.0" });

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        AssertNothingChanged();
    }

    /// <summary>
    ///     Kassandra round 1, finding 1: a create_tenant that timed out may have created the tenant, which the guard
    ///     resumes only after provision_current_user_as_admin - the text says so instead of a plain "call again".
    /// </summary>
    [Fact]
    public async Task Starter_CreateTimesOut_SaysToProvisionFirst_ThenCallAgain()
    {
        MockAssetClient.Setup(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var result = await CreateStarter();

        result.FailedStep.Should().Be("create_tenant");
        result.ErrorMessage.Should().Contain("timed out").And.Contain("provision_current_user_as_admin with targetTenantId=")
            .And.NotContain("again for the same tenant to complete the remaining steps");
    }

    /// <summary>
    ///     Kassandra round 1, finding 4: the parent is not the home tenant and its cached exchanged token runs out within
    ///     the margin - it is exchanged again; the home token is not refreshed.
    /// </summary>
    [Fact]
    public async Task Starter_NonHomeParentWithAnExpiringExchangedToken_IsExchangedAgain_WithoutAHomeRefresh()
    {
        const string parent = "parent-x";
        GivenSession(DateTime.UtcNow.AddHours(1), "refresh-1");
        MockTenantResolution.Setup(t => t.ResolveTenantId(parent)).Returns(parent);
        var cache = new Dictionary<string, McpSessionTokens>();
        MockTokenStore.Setup(s => s.GetTenantTokens(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string tenant) => cache.GetValueOrDefault(tenant));
        MockTokenStore.Setup(s => s.SetTenantTokens(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<McpSessionTokens>()))
            .Callback((string _, string tenant, McpSessionTokens t) => cache[tenant] = t);
        MockTokenStore.Setup(s => s.RemoveTenantTokens(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string _, string tenant) => cache.Remove(tenant));
        var parentExchanges = 0;
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), parent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var expires = ++parentExchanges == 1 ? DateTime.UtcNow.AddSeconds(70) : DateTime.UtcNow.AddHours(1);
                return new McpSessionTokens
                {
                    AccessToken = TestJwt.CreateFull(parent, DefaultCallerSubjectId, null, expires, DefaultCallerRole),
                    ExpiresAtUtc = expires
                };
            });

        var result = await TenantManagementTools.CreateTenant(MockServer.Object, Child, Database, tenantId: parent,
            starter: true, cancellationToken: TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        parentExchanges.Should().BeGreaterThanOrEqualTo(2, "the expiring exchanged token was dropped and exchanged again");
        MockTokenStore.Verify(s => s.RemoveTenantTokens(It.IsAny<string>(), parent), Times.AtLeastOnce);
        _refresher.Verify(r => r.RefreshAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "the home token is fresh");
    }

    /// <summary>
    ///     Kassandra round 1, finding 4: no session store, only the MCP client's request bearer, and it expires within the
    ///     margin - refused before anything is created (the server cannot renew it).
    /// </summary>
    [Fact]
    public async Task Starter_RequestBearerExpiringSoon_WithoutASessionStore_IsRefusedBeforeAnythingIsCreated()
    {
        GivenUnauthenticated();
        TestHttpContext.Request.Headers.Authorization =
            "Bearer " + SessionToken(DateTime.UtcNow.AddSeconds(70));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Nothing was created").And.Contain("cannot refresh");
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    /// <summary>Kassandra round 1, finding 3: a base blueprint with a pre-release version still counts as a base blueprint.</summary>
    [Fact]
    public async Task Starter_ExistingTenantWithPreReleaseBaseBlueprints_IsResumed()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.TenantMode-1.0.0-preview.3" });
        _installations.Add(new BlueprintInstallationDto { BlueprintId = "System.Identity.Bootstrap-1.0.0-20261129" });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        Outcomes(result).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
    }

    private void AssertNothingChanged()
    {
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.ApplyStarterDefaultSpendCapAsync(It.IsAny<string>()), Times.Never);
        DeployCalls.Should().BeEmpty();
    }

    /// <summary>AB#8452: not the shape of a fresh tenant (two sites): nothing is deployed, the sequence goes on.</summary>
    [Fact]
    public async Task Starter_FallbackWithoutTheFreshShape_DeploysNothing()
    {
        _platformEnables = false;
        _freshSiteCount = 2;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Outcome.Should().Be("skipped");
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("2 deployment site(s)");
        DeployCalls.Should().BeEmpty();
        result.StarterSteps.Single(s => s.Step == "verify_ready").Detail.Should().Contain("not checked");
    }

    /// <summary>
    ///     Finding 2: deploy_defaults applies the controller's rule (StarterDeploymentService) - an Edge site, or a second
    ///     workload on the site next to the adapter, is not the fresh shape, so nothing is deployed.
    /// </summary>
    [Theory]
    [InlineData(false, 0, "is not a Cloud site")]
    [InlineData(true, 1, "hosts 2 workload(s)")]
    public async Task Starter_FallbackOnAShapeTheControllerRefuses_DeploysNothing(bool cloud, int otherWorkloads,
        string reason)
    {
        _platformEnables = false;
        _siteIsCloud = cloud;
        _otherWorkloads = otherWorkloads;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var step = result.StarterSteps.Single(s => s.Step == "deploy_defaults");
        step.Outcome.Should().Be("skipped");
        step.Detail.Should().Contain(reason);
        DeployCalls.Should().BeEmpty();
    }

    /// <summary>AB#8452: a refused deploy fails deploy_defaults; enable_ai and the later steps do not run.</summary>
    [Fact]
    public async Task Starter_DeployRefused_FailsAtDeployDefaults()
    {
        _platformEnables = false;
        CkMethods.Fails("METHOD_FORBIDDEN", "needs CommunicationManagement");

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("deploy_defaults");
        result.ErrorMessage.Should().Contain("METHOD_FORBIDDEN");
        Outcomes(result).Should().EndWith(["deploy_defaults=failed", "enable_ai=notRun", "default_spend_cap=notRun",
            "verify_ready=notRun"]);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Starter_SecondCall_SkipsEveryFinishedStep()
    {
        (await CreateStarter()).IsSuccess.Should().BeTrue();

        var again = await CreateStarter();

        again.IsSuccess.Should().BeTrue(again.ErrorMessage);
        Outcomes(again).Should().Equal("create_tenant=skipped", "provision_admin=skipped", "install_blueprint=skipped",
            "enable_communication=skipped", "deploy_defaults=skipped", "enable_ai=skipped", "default_spend_cap=skipped",
            "verify_ready=done");
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(Child), Times.Never);
        DeployCalls.Should().BeEmpty();
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Starter_FailingStep_IsNamed_LaterStepsNotRun_AndARetryCompletesOnlyTheRest()
    {
        // Fallback path: the site and adapter are deployed before enable_ai fails, so the retry needs no deploy.
        _platformEnables = false;
        MockAiClient.SetupSequence(c => c.EnableAsync(Child))
            .ThrowsAsync(new InvalidOperationException("Communication is not ready yet"))
            .Returns(() =>
            {
                _features = Status(true, true);
                return Task.CompletedTask;
            });

        var first = await CreateStarter();

        first.IsSuccess.Should().BeFalse();
        first.FailedStep.Should().Be("enable_ai");
        first.ErrorMessage.Should().Contain("enable_ai").And.Contain("Communication is not ready yet");
        Outcomes(first).Should().Equal("create_tenant=done", "provision_admin=skipped", "install_blueprint=done",
            "enable_communication=done", "deploy_defaults=done", "enable_ai=failed", "default_spend_cap=notRun",
            "verify_ready=notRun");

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().Equal("create_tenant=skipped", "provision_admin=skipped", "install_blueprint=skipped",
            "enable_communication=skipped", "deploy_defaults=skipped", "enable_ai=done", "default_spend_cap=skipped",
            "verify_ready=done");
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Once);
        DeployCalls.Should().HaveCount(2, "the first call deployed site and adapter; the retry deploys nothing");
    }

    /// <summary>
    ///     AB#10245: the platform enabled AI between the step's read and its own enable, so the AI service refused the
    ///     call ("already enabled", or a 500 while the platform's enable went through). AI is on afterwards: the step is
    ///     done, not failed, and the run completes in one call.
    /// </summary>
    [Fact]
    public async Task Starter_EnableAiRacesThePlatform_AndFails_ButAiIsOn_StepIsDone()
    {
        _platformEnables = false;
        MockAiClient.Setup(c => c.EnableAsync(Child))
            .Callback(() => _features = Status(true, true))
            .ThrowsAsync(new InvalidOperationException("AI Services are already enabled for the tenant"));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var ai = result.StarterSteps.Single(s => s.Step == "enable_ai");
        ai.Outcome.Should().Be("done");
        ai.Detail.Should().Contain("by the platform").And.Contain("already enabled");
    }

    /// <summary>AB#10245: a failed enable with AI still off afterwards stays a failure of the step.</summary>
    [Fact]
    public async Task Starter_EnableAiFails_AndAiStaysOff_StepFails()
    {
        _platformEnables = false;
        MockAiClient.Setup(c => c.EnableAsync(Child)).ThrowsAsync(new InvalidOperationException("boom"));

        var result = await CreateStarter();

        result.FailedStep.Should().Be("enable_ai");
        result.ErrorMessage.Should().Contain("boom");
    }

    /// <summary>
    ///     Finding 4 / AB#10080: the platform enables Communication only after some reads and AI later still. The sequence
    ///     waits for Communication only, then enables AI itself (idempotent) instead of waiting for it; Communication is
    ///     not enabled twice.
    /// </summary>
    [Fact]
    public async Task Starter_PlatformEnablesLate_AndAiLater_TheSequenceWaitsOnlyForCommunication()
    {
        StarterTenantSequence.EnableWaitAttempts = 10;
        _platformEnableAfterReads = 2;
        _aiEnableAfterReads = 3;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        result.StarterSteps.Single(s => s.Step == "enable_ai").Detail.Should().Contain("enabled by this call");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(Child), Times.Once);
    }

    /// <summary>
    ///     Finding 4: the waits take the request's cancellation token. A cancelled request stops at once, names the step
    ///     it stopped at, and runs no fallback enable or deploy.
    /// </summary>
    [Fact]
    public async Task Starter_CancelledRequest_StopsTheWait_AndRunsNoFallback()
    {
        _platformEnables = false;
        StarterTenantSequence.WaitDelay = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), false))
            .Callback(() => cts.Cancel())
            .ReturnsAsync((string tenant, string id, bool _) => new BlueprintApplyResultDto
            {
                Success = true, TenantId = tenant, BlueprintId = id, ApplicationMode = "Install", ArchiveActivations = []
            });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await CreateStarter(cancellationToken: cts.Token);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the 30 s wait is cancelled");
        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("enable_communication");
        result.ErrorMessage.Should().Contain("cancelled");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        DeployCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Starter_UnauthenticatedCaller_IsRefusedBeforeAnythingIsCreated()
    {
        GivenUnauthenticated();

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.StarterSteps.Should().BeEmpty();
        MockAssetClient.Verify(c => c.GetTenantsAsync(), Times.Never);
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    /// <summary>Minor 5: starterBlueprintId must be a System.Ai.Starter blueprint; another id is refused up front.</summary>
    [Fact]
    public async Task Starter_BlueprintIdThatIsNoStarter_IsRefusedBeforeAnythingIsCreated()
    {
        var result = await CreateStarter("Samples.PipelineBasics-2.0.0");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not a System.Ai.Starter blueprint").And.Contain("Nothing was created");
        MockAssetClient.Verify(c => c.GetTenantsAsync(), Times.Never);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Fact]
    public async Task Starter_ClientCredentialsCaller_IsRefusedBeforeAnythingIsCreated()
    {
        GivenServicePrincipalCaller("agent-client", DefaultTenantId, "TenantManagement");

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("user session").And.Contain("Nothing was created");
        result.StarterSteps.Should().BeEmpty();
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
        MockAssetClient.Verify(c => c.GetTenantsAsync(), Times.Never);
    }

    [Fact]
    public async Task Starter_WithScratch_IsRefusedBeforeAnythingIsCreated()
    {
        var result = await CreateStarter(scratch: true);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("scratch").And.Contain("Nothing was created");
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Starter_ProvisionsTheCallerAsAdmin_WhenItHasNoTokenForTheNewTenantYet()
    {
        var exchanges = 0;
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string subjectToken, string _, CancellationToken _) =>
                ++exchanges == 1 ? null : new McpSessionTokens { AccessToken = subjectToken, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) });
        CkMethods.Succeeds(new RtAdminProvisioningResultRecordDto
        {
            SourceTenantId = DefaultTenantId, SourceUserName = "alice", Outcome = "created"
        });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "provision_admin").Outcome.Should().Be("done");
        CkMethods.OperationNames.Should().Contain(n => n != null && n.Contains("ProvisionCurrentUser"));
    }

    [Fact]
    public async Task Starter_NoAccessToTheNewTenant_FailsAtProvisioning_WithoutEnablingAnything()
    {
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((McpSessionTokens?)null);
        CkMethods.Succeeds(new RtAdminProvisioningResultRecordDto { SourceTenantId = DefaultTenantId, Outcome = "created" });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("provision_admin");
        Outcomes(result).Should().Equal("create_tenant=done", "provision_admin=failed", "install_blueprint=notRun",
            "enable_communication=notRun", "deploy_defaults=notRun", "enable_ai=notRun", "default_spend_cap=notRun",
            "verify_ready=notRun");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Starter_WithoutAStarterInTheCatalogs_FailsAtTheBlueprintStep()
    {
        MockAssetClient.Setup(c => c.ListBlueprintsAsync(It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new BlueprintCatalogListResponseDto { Items = [], TotalCount = 0 });

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("install_blueprint");
        result.ErrorMessage.Should().Contain("refresh_blueprint_catalogs");
    }

    [Fact]
    public async Task Starter_ExplicitBlueprintId_IsInstalledAsGiven()
    {
        var result = await CreateStarter("System.Ai.Starter-1.0.0");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, "System.Ai.Starter-1.0.0", false), Times.Once);
        MockAssetClient.Verify(c => c.ListBlueprintsAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    ///     AB#9573: a starter blueprint without the builder agent (e.g. System.Ai.Starter 1.0.0 with System.Ai.Builder 1.1)
    ///     installs, but the tenant is not ready: verify_ready fails and names what is missing; once the agent is there a
    ///     repeated call checks again (verify_ready is never skipped) and succeeds without reinstalling.
    /// </summary>
    [Fact]
    public async Task Starter_WithoutTheBuilderAgent_FailsAtVerifyReady_AndARetryChecksAgain()
    {
        _readyMissing[Child] = "no System.Ai/Agent 'builder-agent'";

        var first = await CreateStarter();

        first.IsSuccess.Should().BeFalse();
        first.FailedStep.Should().Be("verify_ready");
        first.ErrorMessage.Should().Contain("builder-agent").And.Contain("System.Ai.Starter 1.1");
        Outcomes(first).Should().Equal("create_tenant=done", "provision_admin=skipped", "install_blueprint=done",
            "enable_communication=done", "deploy_defaults=skipped", "enable_ai=done", "default_spend_cap=skipped",
            "verify_ready=failed");

        _readyMissing.Remove(Child);
        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().Contain("install_blueprint=skipped").And.EndWith("verify_ready=done");
        _readyProbes.Should().Be(2);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Starter_ReadyProbeThrows_FailsAtVerifyReady()
    {
        StarterTenantSequence.ReadyProbe = (_, _) => throw new InvalidOperationException("repository unavailable");

        var result = await CreateStarter();

        result.FailedStep.Should().Be("verify_ready");
        result.ErrorMessage.Should().Contain("repository unavailable");
    }

    // AB#9572: default_spend_cap. The parent of the test calls is DefaultTenantId; registering it as the system tenant
    // plays the platform operator's starter path.
    private void GivenParentIsTheSystemTenant() =>
        TestServiceProvider.RegisterService<IOptions<OctoSystemConfiguration>>(
            Microsoft.Extensions.Options.Options.Create(new OctoSystemConfiguration { SystemTenantId = DefaultTenantId }));

    private static StarterSpendCapResultDto CapResult(string outcome, string? keySource = null, decimal? cap = null) =>
        new()
        {
            TenantId = Child, Outcome = outcome,
            KeySource = keySource ?? (outcome == "notConfigured" ? "None" : "CentralKey"),
            CapMonthlyEur = cap ?? (outcome == "notConfigured" ? 0m : 20m), Message = $"cap {outcome}"
        };

    [Fact]
    public async Task Starter_InTheSystemTenant_AppliesTheDefaultCap_Once()
    {
        GivenParentIsTheSystemTenant();
        MockAiClient.SetupSequence(c => c.ApplyStarterDefaultSpendCapAsync(Child))
            .ReturnsAsync(CapResult(StarterSpendCapResultDto.Created))
            .ReturnsAsync(CapResult(StarterSpendCapResultDto.Exists));

        var first = await CreateStarter();
        var again = await CreateStarter();

        first.IsSuccess.Should().BeTrue(first.ErrorMessage);
        first.StarterSteps.Single(s => s.Step == "default_spend_cap").Outcome.Should().Be("done");
        first.StarterSteps.Single(s => s.Step == "default_spend_cap").Detail.Should().Be("cap created");
        first.Message.Should().Contain("is app-ready").And.NotContain("NOT app-ready");
        again.Message.Should().Contain("is app-ready", "an existing cap entry keeps the gateway open");
        again.IsSuccess.Should().BeTrue(again.ErrorMessage);
        again.StarterSteps.Single(s => s.Step == "default_spend_cap").Outcome.Should().Be("skipped");
        MockAiClient.Verify(c => c.ApplyStarterDefaultSpendCapAsync(Child), Times.Exactly(2));
    }

    [Theory]
    [InlineData("None", 0)]
    [InlineData("None", 20)]
    [InlineData("CentralKey", 0)]
    [InlineData("ByoKey", 20)]
    public async Task Starter_ExistingCapEntryThatKeepsTheGatewayClosed_IsNotReportedAppReady(string keySource,
        int cap)
    {
        // The AI service answers exists for every entry and changes nothing, also for an explicit None or a cap of 0.
        GivenParentIsTheSystemTenant();
        MockAiClient.Setup(c => c.ApplyStarterDefaultSpendCapAsync(Child))
            .ReturnsAsync(CapResult(StarterSpendCapResultDto.Exists, keySource, cap));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "default_spend_cap").Outcome.Should().Be("skipped");
        result.Message.Should().Contain("NOT app-ready");
        result.StarterSteps.Single(s => s.Step == "verify_ready").Detail.Should().Contain("gateway closed");
    }

    [Fact]
    public async Task Starter_InAChildTenant_SkipsTheDefaultCap_WithoutAskingTheAiService()
    {
        // The default fixture: the parent is no system tenant (a tenant administrator's starter path, abuse case 1).
        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var step = result.StarterSteps.Single(s => s.Step == "default_spend_cap");
        step.Outcome.Should().Be("skipped");
        step.Detail.Should().Contain("not the system tenant").And.Contain("key source None");
        MockAiClient.Verify(c => c.ApplyStarterDefaultSpendCapAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Starter_SystemTenantWithoutConfiguredDefault_SkipsTheCap_AndCompletes()
    {
        GivenParentIsTheSystemTenant();
        MockAiClient.Setup(c => c.ApplyStarterDefaultSpendCapAsync(Child))
            .ReturnsAsync(CapResult(StarterSpendCapResultDto.NotConfigured));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "default_spend_cap").Outcome.Should().Be("skipped");
        Outcomes(result).Last().Should().Be("verify_ready=done");
    }

    [Fact]
    public async Task Starter_AiServiceRefusesTheCaller_SkipsTheCap_WithTheReason()
    {
        GivenParentIsTheSystemTenant();
        MockAiClient.Setup(c => c.ApplyStarterDefaultSpendCapAsync(Child))
            .ThrowsAsync(new ServiceClientResultException("forbidden", HttpStatusCode.Forbidden));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var step = result.StarterSteps.Single(s => s.Step == "default_spend_cap");
        step.Outcome.Should().Be("skipped");
        step.Detail.Should().Contain("403").And.Contain("TenantManagement");
        result.Message.Should().Contain("NOT app-ready for LLM use");
    }

    [Fact]
    public async Task Starter_AiServiceError_FailsAtTheCap_AndSkipsTheReadyCheck()
    {
        GivenParentIsTheSystemTenant();
        MockAiClient.Setup(c => c.ApplyStarterDefaultSpendCapAsync(Child))
            .ThrowsAsync(new ServiceClientResultException("boom", HttpStatusCode.InternalServerError));

        var result = await CreateStarter();

        result.IsSuccess.Should().BeFalse();
        result.FailedStep.Should().Be("default_spend_cap");
        Outcomes(result).Should().EndWith(["default_spend_cap=failed", "verify_ready=notRun"]);
        _readyProbes.Should().Be(0);
    }

    [Fact]
    public async Task WithoutStarter_CreateTenant_IsUnchanged()
    {
        var result = await TenantManagementTools.CreateTenant(MockServer.Object, Child, Database, cancellationToken: TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.StarterSteps.Should().BeEmpty();
        _readyProbes.Should().Be(0);
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.ApplyStarterDefaultSpendCapAsync(It.IsAny<string>()), Times.Never);
    }

    // ----- AB#10080: the call budget -----

    private static readonly string[] AllSteps =
    [
        "create_tenant", "provision_admin", "install_blueprint", "enable_communication", "deploy_defaults", "enable_ai",
        "default_spend_cap", "verify_ready"
    ];

    /// <summary>The steps from <paramref name="first" /> on, all pending.</summary>
    private static IEnumerable<string> PendingFrom(string first) =>
        AllSteps.SkipWhile(s => s != first).Select(s => $"{s}=pending");

    private void AssertProgress(CreateTenantResponse result, string nextStep)
    {
        result.IsSuccess.Should().BeTrue("a budget stop is progress, not an error");
        result.InProgress.Should().BeTrue();
        result.NextStep.Should().Be(nextStep);
        result.FailedStep.Should().BeNull();
        result.ErrorMessage.Should().BeNull();
        result.CreatedTenantId.Should().Be(Child);
        result.Message.Should().Contain($"continue from '{nextStep}'")
            .And.Contain("create_tenant with starter=true again for the same tenant");
        Outcomes(result).Should().EndWith(PendingFrom(nextStep));
        Outcomes(result).Should().NotContain(o => o.EndsWith("=failed") || o.EndsWith("=notRun"));
    }

    /// <summary>
    ///     AB#10080 (1): create and provision used up so much of the budget that the install cannot start - the call
    ///     returns its progress instead of running into the client's 60 s limit, and the next call continues with the
    ///     install; nothing is created or installed twice.
    /// </summary>
    [Fact]
    public async Task Starter_BudgetUsedUpBeforeTheInstall_ReturnsProgress_AndTheNextCallContinues()
    {
        _createTakes = TimeSpan.FromSeconds(20);

        var first = await CreateStarter();

        AssertProgress(first, "install_blueprint");
        Outcomes(first).Should().StartWith(["create_tenant=done", "provision_admin=skipped", "install_blueprint=pending"]);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.InProgress.Should().BeFalse();
        second.NextStep.Should().BeNull();
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
        Outcomes(second).Should().NotContain(o => o.EndsWith("=pending") || o.EndsWith("=failed"));
        MockAssetClient.Verify(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 (1, 2): the platform has not enabled Communication when the budget runs low in the wait, and its grace
    ///     since the install is not over - the call stops with progress (no fallback, no deploy); the next call continues
    ///     the wait and finds the platform's enable, without a second install or an own enable.
    /// </summary>
    [Fact]
    public async Task Starter_BudgetUsedUpInTheCommunicationWait_TheNextCallContinuesTheWait()
    {
        StarterTenantSequence.EnableWaitAttempts = 10;
        _platformEnables = false;
        _installTakes = TimeSpan.FromSeconds(20);
        _featureReadTakes = TimeSpan.FromSeconds(3);

        var first = await CreateStarter();

        AssertProgress(first, "enable_communication");
        Outcomes(first).Should().StartWith(["create_tenant=done", "provision_admin=skipped", "install_blueprint=done"]);
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAiClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        DeployCalls.Should().BeEmpty();

        // The platform's enable lands during the next call's wait (after the guard's and the first read of the call).
        _featureReadTakes = TimeSpan.Zero;
        _platformEnablePending = true;
        _platformEnableAfterReads = 2;

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.InProgress.Should().BeFalse();
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped",
            "install_blueprint=skipped", "enable_communication=done"]);
        second.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 (2): the wait for the platform is bounded across calls by the grace since the starter install - when
    ///     the platform never enables Communication, the call after the grace enables it itself (once) and completes.
    /// </summary>
    [Fact]
    public async Task Starter_PlatformNeverEnables_TheCallAfterTheGraceEnablesItself_Once()
    {
        StarterTenantSequence.EnableWaitAttempts = 10;
        _platformEnables = false;
        _installTakes = TimeSpan.FromSeconds(20);
        _featureReadTakes = TimeSpan.FromSeconds(3);

        AssertProgress(await CreateStarter(), "enable_communication");

        _featureReadTakes = TimeSpan.Zero;
        _clock.Advance(StarterTenantSequence.PlatformEnableGrace);

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("fallback");
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Once);
        MockAiClient.Verify(c => c.EnableAsync(Child), Times.Once);
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
    }

    /// <summary>
    ///     AB#10080 (2): the platform enables Communication but never AI (test-2). The sequence does not wait for AI: the
    ///     wait ends with the Communication enable, and enable_ai enables AI itself.
    /// </summary>
    [Fact]
    public async Task Starter_AiNotEnabledByThePlatform_EnableAiRuns_WithoutWaitingForIt()
    {
        StarterTenantSequence.EnableWaitAttempts = 10;
        _aiEnableAfterReads = 1000;

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "enable_communication").Detail.Should().Contain("by the platform");
        var ai = result.StarterSteps.Single(s => s.Step == "enable_ai");
        ai.Outcome.Should().Be("done");
        ai.Detail.Should().Contain("enabled by this call");
        MockAiClient.Verify(c => c.EnableAsync(Child), Times.Once);
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
        _featureReads.Should().Be(3, "one read before the install, one in the wait (Communication on), one in enable_ai");
    }

    /// <summary>
    ///     AB#10080 (1, 4; Kassandra round 1, finding 2): the budget runs low while deploy_defaults waits for the
    ///     controller, which still has time. The call stops with progress instead of deploying beside the controller; the
    ///     controller deploys late, between the calls, and the next call deploys nothing.
    /// </summary>
    [Fact]
    public async Task Starter_BudgetRunsLowInTheDeployWait_StopsWithProgress_AndTheControllerDeploysAlone()
    {
        _controllerDeploysAfterReads = null;
        StarterTenantSequence.DeployWaitAttempts = 20;
        _installTakes = TimeSpan.FromSeconds(14);
        _siteReadTakes = TimeSpan.FromSeconds(3);

        var first = await CreateStarter();

        AssertProgress(first, "deploy_defaults");
        first.StarterSteps.Single(s => s.Step == "enable_communication").Outcome.Should().Be("done");
        DeployCalls.Should().BeEmpty("the controller still had time; deploying now would race it");

        // The controller deploys late, between the two calls.
        _siteReadTakes = TimeSpan.Zero;
        _controllerDeploysAfterReads = 0;

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().ContainInConsecutiveOrder("enable_communication=skipped", "deploy_defaults=skipped");
        second.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("already deployed");
        DeployCalls.Should().BeEmpty("no double deploy");
    }

    /// <summary>
    ///     AB#10080 (Kassandra round 1, finding 1): call 1 stops in the Communication wait, the platform's enable lands
    ///     between the calls and the controller has not deployed yet. Call 2 sees Communication on, but on a starter
    ///     tenant that is the platform path: it waits for the controller instead of skipping deploy_defaults, deploys
    ///     nothing itself and completes.
    /// </summary>
    [Fact]
    public async Task Starter_PlatformEnableLandsBetweenTheCalls_TheNextCallWaitsForTheController()
    {
        StarterTenantSequence.EnableWaitAttempts = 10;
        _platformEnables = false;
        _installTakes = TimeSpan.FromSeconds(20);
        _featureReadTakes = TimeSpan.FromSeconds(3);

        AssertProgress(await CreateStarter(), "enable_communication");

        _featureReadTakes = TimeSpan.Zero;
        PlatformEnables();
        _controllerDeploysAfterReads = _siteReads + 2; // the guard reads once, deploy_defaults waits one read

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().ContainInConsecutiveOrder("enable_communication=skipped", "deploy_defaults=skipped");
        second.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("already deployed by the platform");
        DeployCalls.Should().BeEmpty();
        MockCommunicationClient.Verify(c => c.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    ///     AB#10080 (Kassandra, incremental run, finding 1): a hand-installed starter on a tenant whose Communication was
    ///     already on counts as a resumed starter tenant (the order is not visible) - deploy_defaults takes the platform
    ///     path and deploys an Undeployed fresh-shape site and adapter, as documented.
    /// </summary>
    [Fact]
    public async Task Starter_HandInstalledStarterWithCommunicationOn_CountsAsAResumedStarterTenant()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _installations.Add(new BlueprintInstallationDto
        {
            BlueprintId = "System.Ai.Starter-1.2.0", InstalledAt = _clock.GetUtcNow().UtcDateTime.AddDays(-3)
        });
        _features = Status(true, true);
        GivenFreshDefaults();

        var result = await CreateStarter();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Outcome.Should().Be("done");
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
    }

    /// <summary>
    ///     AB#10080 (Kassandra, incremental run, finding 1): Communication was on before this call installs the starter
    ///     and the install used up the budget - the call does not stop between the install and the skips of
    ///     enable_communication and deploy_defaults (the next call would see a resumed starter tenant); it stops later.
    /// </summary>
    [Fact]
    public async Task Starter_CommunicationOnBeforeTheInstall_NoBudgetStopBeforeTheSkips()
    {
        _children.Add(new TenantDto { TenantId = Child, Database = Database });
        _features = Status(true, false);
        _installTakes = TimeSpan.FromSeconds(30);

        var result = await CreateStarter();

        AssertProgress(result, "enable_ai");
        Outcomes(result).Should().ContainInConsecutiveOrder("install_blueprint=done", "enable_communication=skipped",
            "deploy_defaults=skipped");
        result.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("before the starter install");
    }

    /// <summary>The caller reaches the child only from the <paramref name="firstWorkingExchange" />-th exchange on.</summary>
    private void GivenAccessFromExchange(int firstWorkingExchange)
    {
        var exchanges = 0;
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), Child, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string subjectToken, string _, CancellationToken _) =>
                ++exchanges < firstWorkingExchange
                    ? null
                    : new McpSessionTokens { AccessToken = subjectToken, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) });
        CkMethods.Succeeds(new RtAdminProvisioningResultRecordDto
        {
            SourceTenantId = DefaultTenantId, SourceUserName = "alice", Outcome = "created"
        });
    }

    /// <summary>
    ///     AB#10080 (review app, minor): the create used up the call budget, but identity needs more attempts - the
    ///     provisioning goes on past the budget (up to the unit's hard limit of 40 s), so no created but unprovisioned tenant is
    ///     left; the call then stops with progress before the install.
    /// </summary>
    [Fact]
    public async Task Starter_CreateUsesUpTheBudget_ProvisioningStillRetries_ThenProgress()
    {
        GivenAccessFromExchange(3);
        _createTakes = TimeSpan.FromSeconds(36);

        var result = await CreateStarter();

        AssertProgress(result, "install_blueprint");
        Outcomes(result).Should().StartWith(["create_tenant=done", "provision_admin=done"]);
        ProvisionCalls.Should().Be(2);
    }

    /// <summary>AB#10080: the provisioning attempts end at the unit's hard limit, so the call stays within 45 s.</summary>
    [Fact]
    public async Task Starter_ProvisioningPastTheHardLimit_FailsAtProvisionAdmin()
    {
        GivenAccessFromExchange(int.MaxValue);
        _createTakes = TimeSpan.FromSeconds(41);

        var result = await CreateStarter();

        result.FailedStep.Should().Be("provision_admin");
        result.ErrorMessage.Should().Contain("1 attempts").And.Contain("provision_current_user_as_admin with targetTenantId=");
        ProvisionCalls.Should().Be(1);
    }

    /// <summary>
    ///     AB#10080: on the platform path the controller wait is bounded across calls - once the controller's deadline
    ///     since the install is over, deploy_defaults deploys what it left Undeployed.
    /// </summary>
    [Fact]
    public async Task Starter_ControllerNeverDeploys_TheCallAfterItsDeadlineDeploys()
    {
        _controllerDeploysAfterReads = null;
        StarterTenantSequence.DeployWaitAttempts = 20;
        _installTakes = TimeSpan.FromSeconds(14);
        _siteReadTakes = TimeSpan.FromSeconds(3);

        AssertProgress(await CreateStarter(), "deploy_defaults");

        _siteReadTakes = TimeSpan.Zero;
        _clock.Advance(StarterTenantSequence.PlatformEnableGrace + StarterTenantSequence.ControllerDeployGrace);

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.StarterSteps.Single(s => s.Step == "deploy_defaults").Detail.Should().Contain("had not deployed them");
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");
    }

    /// <summary>
    ///     AB#10080 (3): a client cancel during the fallback enable of Communication does not cut deploy_defaults off -
    ///     the unit finishes (site and adapter deployed), the sequence stops before enable_ai, and a repeated call
    ///     completes without deploying or enabling anything twice.
    /// </summary>
    [Fact]
    public async Task Starter_CancelDuringTheCommunicationEnable_StillDeploys_AndAResumeCompletes()
    {
        _platformEnables = false;
        using var cts = new CancellationTokenSource();
        MockCommunicationClient.Setup(c => c.EnableAsync(Child))
            .Callback(() =>
            {
                _features = Status(true, _features.AiServices?.TenantEnabled == true);
                GivenFreshDefaults();
                cts.Cancel();
            })
            .Returns(Task.CompletedTask);

        var first = await CreateStarter(cancellationToken: cts.Token);

        first.FailedStep.Should().Be("enable_ai");
        first.ErrorMessage.Should().Contain("cancelled");
        first.StarterSteps.Single(s => s.Step == "deploy_defaults").Outcome.Should().Be("done");
        DeployCalls.Should().Equal("SystemCommunicationDeploymentSiteDeploy", "SystemCommunicationAdapterDeploy");

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        MockCommunicationClient.Verify(c => c.EnableAsync(Child), Times.Once);
        DeployCalls.Should().HaveCount(2);
        MockAssetClient.Verify(c => c.ApplyBlueprintAsync(Child, It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    ///     AB#10080 (3): a client cancel right after the create does not leave a tenant the caller cannot reach - the
    ///     provisioning still runs (one unit with the create), the sequence stops before the install, and a repeated call
    ///     resumes without provision_current_user_as_admin.
    /// </summary>
    [Fact]
    public async Task Starter_CancelRightAfterTheCreate_StillProvisions_AndAResumeCompletes()
    {
        GivenNoAccessUntilProvisioned();
        using var cts = new CancellationTokenSource();
        MockAssetClient.Setup(c => c.CreateTenantAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string id, string db) =>
            {
                _children.Add(new TenantDto { TenantId = id, Database = db });
                GivenBaseBlueprints();
                cts.Cancel();
            })
            .Returns(Task.CompletedTask);

        var first = await CreateStarter(cancellationToken: cts.Token);

        Outcomes(first).Should().StartWith(["create_tenant=done", "provision_admin=done", "install_blueprint=failed"]);
        first.ErrorMessage.Should().Contain("cancelled").And.Contain("again for the same tenant");

        var second = await CreateStarter();

        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        Outcomes(second).Should().StartWith(["create_tenant=skipped", "provision_admin=skipped", "install_blueprint=done"]);
    }
}
