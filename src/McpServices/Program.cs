// NLog: Set up the logger first to catch all errors

using McpServices.Resources;
using Meshmakers.Octo.Backend.McpServices;
using Meshmakers.Octo.Backend.McpServices.Configuration;
using Meshmakers.Octo.Backend.McpServices.Consumers;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Extensions;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Extensions;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Observability;
using Meshmakers.Octo.Services.Swagger.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using NLog;
using NLog.Web;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

var nLogFactory = LogManager.Setup().RegisterNLogWeb().LoadConfigurationFromFile("nlog.config").LogFactory;
var logger = nLogFactory.GetCurrentClassLogger();

try
{
    logger.Debug("init main");

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = Directory.GetCurrentDirectory(),
        WebRootPath = "wwwroot"
    });

    builder.AddObservability()
        .AddSystemContextHealthCheck();

    // Configure existing options
    builder.Services.Configure<OctoSystemConfiguration>(options =>
        builder.Configuration.GetSection("System").Bind(options));
    builder.Services.Configure<McpServiceOptions>(options =>
        builder.Configuration.GetSection("Mcp").Bind(options));
    // Fail startup fast on a missing/relative PublicUrl — it is the RFC 9728 resource identifier the
    // MCP challenge scheme advertises and the RFC 8707 resource indicator interactive clients send;
    // the identity blueprint seeds a matching ApiResource from the same value. A bad value silently
    // breaks interactive login with invalid_target, so refuse to start instead.
    builder.Services.AddSingleton<IValidateOptions<McpServiceOptions>, ValidateMcpServiceOptions>();
    builder.Services.AddOptions<McpServiceOptions>().ValidateOnStart();

    // Honor X-Forwarded-Proto/-For from the cluster ingress. The MCP challenge handler (.AddMcp)
    // builds the WWW-Authenticate `resource_metadata` URL from the request scheme; behind the
    // TLS-terminating ingress the forwarded request arrives as http, so without this the 401 would
    // advertise `http://…/.well-known/oauth-protected-resource` even though the service is https —
    // breaking spec-strict interactive clients. The pod is only reachable via the ingress, so trust
    // the forwarded headers from any peer (clear the loopback-only default proxy/network allow-list).
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });

    // Configure new dynamic tool options
    builder.Services.Configure<DynamicToolOptions>(options =>
        builder.Configuration.GetSection("DynamicTools").Bind(options));

    // Endpoint URLs of the OctoMesh backend services used by SDK-based MCP tools.
    builder.Services.Configure<OctoServiceUrlOptions>(options =>
        builder.Configuration.GetSection("OctoServiceUrls").Bind(options));

    // AB#5037: SSRF policy for Url-kind AiKnowledgeSource fetches. Defaults are restrictive
    // (http/https only, no private/link-local/metadata targets, 1 MiB, 10 s, 3 re-validated
    // redirects); an operator opts specific internal hosts back in via KnowledgeFetch:AllowedHosts.
    builder.Services.Configure<KnowledgeFetchOptions>(options =>
        builder.Configuration.GetSection("KnowledgeFetch").Bind(options));

    // NLog: Setup NLog for Dependency injection
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(LogLevel.Trace);
    // AB#8418: the MCP SDK logs JSON-RPC payloads (tool arguments such as passwords) at Trace - never let them through.
    builder.Logging.AddMcpPayloadLogFilter();
    builder.Host.UseNLog();

    // additional providers here needed.
    // allow environment variables to override values from other providers.
    builder.Configuration.AddEnvironmentVariables("OCTO_").AddCommandLine(args)
        .AddUserSecrets(typeof(Program).Assembly, true);

    builder.Services
        .AddScopedMultipleInterfaces<DefaultConfigurationCreatorService, IDefaultConfigurationCreatorService,
            IConfigurationService>();

    // Add new dynamic tool services
    builder.Services.AddSingleton<IDynamicToolService, DynamicToolService>();
    builder.Services.AddScoped<IToolExecutionService, ToolExecutionService>();
    builder.Services.AddTransient<IRtEntityToDtoMapper, AccessAwareRtEntityToDtoMapper>(); // AB#8043: never the bare SDK mapper (Hidden values)

    // Add MCP authentication and tenant resolution services
    builder.Services.AddSingleton<IMcpSessionTokenStore, McpSessionTokenStore>();
    builder.Services.AddSingleton<ISessionTokenRefresher, SessionTokenRefresher>();
    builder.Services.AddSingleton<ITenantTokenExchanger, TenantTokenExchanger>();
    // AB#9729: agent tokens (octo_agent) are exchanged for octo_api tokens before any downstream call.
    builder.Services.AddSingleton<IAgentTokenExchanger, AgentTokenExchanger>();
    // AB#8480: proposals of interactive agent runs (ActionRecord on system sessions) and the confirm-token path.
    builder.Services.AddSingleton<IAgentProposalStore, AgentProposalStore>();
    builder.Services.AddSingleton<AgentProposalFlow>();
    // AB#10850: the knowledge read log is written only while its owned-only read policy is in force and settled.
    builder.Services.AddSingleton(new KnowledgeReadPolicyGate());
    // AB#10273 (Tyr's condition 2): records the chart version the operator installed for a confirmed deploy_workload.
    builder.Services.AddSingleton(sp => new AgentDeployOutcomeRecorder(sp.GetRequiredService<IAgentProposalStore>(),
        AgentDeployOutcomeRecorder.SystemReader(sp.GetRequiredService<ISystemContext>()), TimeProvider.System,
        sp.GetService<ILogger<AgentDeployOutcomeRecorder>>()));
    builder.Services.AddSingleton<IAgentDeployOutcomeRecorder>(sp => sp.GetRequiredService<AgentDeployOutcomeRecorder>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentDeployOutcomeRecorder>());
    builder.Services.AddSingleton<IAgentPipelineValidator, AgentPipelineValidator>();
    builder.Services.AddTransient<ITenantResolutionService, TenantResolutionService>();
    builder.Services.AddSingleton<IOctoServiceClientFactory, OctoServiceClientFactory>();
    // The one-time transfer key lifetime comes from Mcp:FileTransferKeyLifetime (validated at start).
    builder.Services.AddSingleton<IFileTransferStore>(sp =>
        new FileTransferStore(sp.GetRequiredService<IOptions<McpServiceOptions>>().Value.FileTransferKeyLifetime));
    builder.Services.AddSingleton<IToolRiskRegistry, ToolRiskRegistry>();
    builder.Services.AddHostedService<FileTransferSweeper>();
    builder.Services.AddHttpClient("identity")
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });
    // AB#9729: the agent token exchange sends the exchange client secret; it validates the certificate unless the
    // development option Mcp:AgentExchangeAcceptAnyServerCertificate is set.
    AgentTokenExchanger.AddExchangeHttpClient(builder.Services);
    // #4146 — the named "github" client targets https://api.github.com. No custom cert
    // handler because GitHub's cert chain is in the system trust store on the worker
    // pod and the adapter image. Timeout pinned so a stuck GitHub side never blocks
    // the MCP request slot indefinitely.
    builder.Services.AddHttpClient("github", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(20);
    });
    // AB#5037 — knowledge-source fetches. AllowAutoRedirect is OFF on purpose: KnowledgeUrlFetcher
    // follows redirects by hand so every hop is re-validated against the SSRF policy; letting the
    // handler follow them would connect to the target before anything could inspect it. The client
    // timeout is left infinite because the fetcher owns one wall-clock budget for the whole redirect
    // chain (a per-request timeout would multiply with the hop count).
    builder.Services.AddHttpClient("knowledge-fetch", c => c.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<IHostAddressResolver, SystemDnsResolver>();
    builder.Services.AddSingleton<KnowledgeUrlPolicy>();
    // AB#8712: answering conventions of knowledge_search, cached per tenant and schema page version.
    builder.Services.AddSingleton<Meshmakers.Octo.Backend.McpServices.Services.Knowledge.KnowledgeConventionsCache>();
    builder.Services.AddSingleton<IKnowledgeUrlFetcher, KnowledgeUrlFetcher>();
    // AB#11102: knowledge_context and the prompt team-context read the composed context from the AI service with the
    // caller's token (the one implementation, shared with Studio's preview); a stuck AI service never blocks a slot long.
    builder.Services.AddHttpClient(Meshmakers.Octo.Backend.McpServices.Services.Knowledge.HttpKnowledgeContextReader.HttpClientName,
        c => c.Timeout = TimeSpan.FromSeconds(30));
    builder.Services.AddSingleton<Meshmakers.Octo.Backend.McpServices.Services.Knowledge.IKnowledgeContextReader,
        Meshmakers.Octo.Backend.McpServices.Services.Knowledge.HttpKnowledgeContextReader>();
    // AB#8475: content guard of knowledge page writes (credentials, PEM, JWT, high-entropy tokens, tenant secrets).
    builder.Services.AddSingleton<Meshmakers.Octo.Backend.McpServices.ContentGuard.IContentGuard,
        Meshmakers.Octo.Backend.McpServices.ContentGuard.ContentGuard>();
    builder.Services.AddSingleton<IGitHubRepoApiClient, GitHubRepoApiClient>();
    // M3 B-2c-schema-availability — runtime GraphQL introspection client. Uses the
    // existing "identity" named HttpClient (already configured for the self-signed
    // ClusterIP certs that asset-services serves on).
    builder.Services.AddSingleton<IRuntimeGraphqlIntrospectionClient, RuntimeGraphqlIntrospectionClient>();
    // AB#5543 — secrets overview (get_secret_inventory) over the same asset-services GraphQL endpoint.
    builder.Services.AddSingleton<IRuntimeSecretInventoryClient, RuntimeSecretInventoryClient>();

    builder.Services.AddCors();

    // AB#5032 (wired here with AB#5047): lets an operator narrow the client-credentials
    // exemption of UseOctoTenantAuthorization() per environment (OCTO_TENANTAUTHORIZATION__…).
    // The defaults reproduce the previous behaviour and only add the audit log.
    builder.Services.AddOctoTenantAuthorization(builder.Configuration);
    // AB#9188: the AI service's MCP service client (Mcp:AiServiceClientId, default octo-ai-adapter) is allow-listed for
    // cross-tenant service calls by default - one explicit id, appended after the section above was bound; a '*' pattern
    // stops the start.
    builder.Services.AddAiServiceClientTenantTrust();

    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            // Make JSON deserialization case-insensitive for better compatibility with MCP clients
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            // Optionally, you can also set the naming policy for serialization
            // options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

    builder.Services.ConfigureOptions<ConfigureDistributionEventHubOptions>();
    builder.Services.ConfigureOptions<ConfigureJwtBearerOptions>();
    builder.Services.ConfigureOptions<ConfigureMcpAuthenticationOptions>();
    builder.Services.ConfigureOptions<ConfigureOpenIdConnectOptions>();
    builder.Services.ConfigureOptions<ConfigureOctoOpenApiOptions>();

    // AB#4315: actually register the JWT bearer handler + authorization services. The
    // ConfigureJwtBearerOptions above only configures the "Bearer" scheme's options — without
    // AddAuthentication().AddJwtBearer() the scheme was never added, so the MCP transport served
    // tenant data with no authentication at all. The token's Authority + ValidIssuer come from
    // ConfigureJwtBearerOptions.
    //
    // The MCP scheme (.AddMcp) is the default *challenge* scheme: an unauthenticated request to a
    // gated /mcp endpoint answers 401 with a WWW-Authenticate header pointing at the Protected
    // Resource Metadata (RFC 9728), and the handler serves that metadata at
    // /.well-known/oauth-protected-resource. This lets an interactive client (Claude Code) discover
    // the authorization server and log in. Token *validation* stays with the JWT bearer scheme.
    // Metadata content comes from ConfigureMcpAuthenticationOptions.
    builder.Services.AddAuthentication(options =>
        {
            options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer()
        .AddMcp(_ => { });

    // AB#5032: gate the MCP transport on the platform API scope instead of "any valid token".
    // See McpAuthorizationPolicy for why the requirement is uniform (one JSON-RPC endpoint carries
    // read and write tools alike, and authorization runs before the body naming the tool is read).
    var mcpRequiredScopes = builder.Configuration.GetSection("Mcp")
        .Get<McpServiceOptions>()?.RequiredApiScopes?.Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(s => s.Trim()).ToArray()
        ?? [CommonConstants.OctoApiFullAccess];
    builder.Services.AddAuthorization(options =>
        McpAuthorizationPolicy.AddMcpTransportPolicy(options, mcpRequiredScopes));

    builder.Services.AddOctoTenantIdRouteConstraint();

    builder.Services.AddOctoServiceInfrastructure("McpServices",
        c =>
        {
            c.AddCommandClient<CreateIdentityDataCommandRequest>(QueueNames.CreateIdentityDataCommand);
            c.AddCommandClient<RemoveRecurringJobsByScheduleGroupRequest>(QueueNames
                .RemoveRecurringJobsByScheduleGroupCommand);

            // c.AddBroadcastEventConsumer<ComControllerAdapterUpdateConsumer, ComControllerAdapterUpdate>();
            // c.AddBroadcastEventConsumer<ComControllerPoolUpdateConsumer, ComControllerPoolUpdate>();
            //
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PreUpdateTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PosUpdateTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PreDeleteTenant>();
        });

    builder.Services.AddRuntimeEngine()
        .AddMongoDbRuntimeRepository()
        // AB#4232: wire the CrateDB StreamData factory so ITenantContext.GetStreamDataRepository()
        // resolves to a real repository instead of returning null. Without this, every
        // stream_data_* MCP tool surfaces the misleading "Stream data is not enabled for this
        // tenant" error even on tenants where StreamData is fully provisioned and queryable
        // via asset-repo's GraphQL surface. The helm chart's streamdata-env (octo-helm-pro
        // 0.x) already emits OCTO_MCP__STREAMDATA{HOST,USER,PASSWORD} + OCTO_STREAMDATA__ENABLED,
        // bound here via ConfigureMcpStreamDataConfiguration → McpServiceOptions.
        .AddCrateDbStreamDataRepository<ConfigureMcpStreamDataConfiguration>();

    // AB#4232: matches asset-repo-services. Auto-imports System.StreamData (incl. CkRollupArchive)
    // into a tenant the first time EnableStreamData runs; without it the engine falls back to the
    // hardcoded 1.0.0 version (TenantContext.EnsureStreamDataCkModelImportedAsync) which is older
    // than the version every cluster ships today and would refuse the import as a downgrade.
    builder.Services.AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.Services.IStreamDataCkModelDescriptor>(
        _ => new Meshmakers.Octo.Runtime.Contracts.MongoDb.Services.StreamDataCkModelDescriptor(
            Meshmakers.Octo.ConstructionKit.Models.StreamData.Generated.System.StreamData.v1.SystemStreamDataCkIds.CkModelId));

    // AB#5157: TTL of the process-wide archive-coverage memo behind
    // ITenantContext.GetArchiveCoverageProvider() / GetArchiveFamilyCoverageService(). Unbound the
    // cache falls back to its own default (60 s); a negative value is rejected at resolve time.
    builder.Services.Configure<ArchiveCoverageOptions>(options =>
        builder.Configuration.GetSection(ArchiveCoverageOptions.SectionName).Bind(options));

    builder.Services.AddOctoApiVersioningAndDocumentation(options =>
    {
        options.Scopes = new Dictionary<string, string>
        {
            {
                CommonConstants.OctoApiFullAccess,
                CommonConstants.OctoApiFullAccessDisplayName
            },
            {
                CommonConstants.OctoApiReadOnly,
                CommonConstants.OctoApiReadOnlyDisplayName
            }
        };

        options.XmlDocDataTransferObjectAssemblies =
            [typeof(AdapterConfigurationDto).Assembly, typeof(RtEntityId).Assembly];
        options.XmlDocOperationAssemblies = [typeof(Program).Assembly];

        options.ApiTitle = McpTexts.Api_Title;
        options.ApiDescription = McpTexts.Api_Description;

        options.ClientId = Constants.McpServicesSwaggerClientId;
        options.AppName = McpTexts.SwaggerClient_Description;
    }).AddVersion();

    // Add MCP services: server instructions (knowledge first, AB#9087) and every tool, resource and prompt
    // of this assembly - see McpServerSetup, which the protocol tests register the same way.
    builder.Services.AddMcpServer(McpServerSetup.ConfigureOptions)
        .WithHttpTransport()
        .WithOctoCapabilities();
    // .WithTools<EchoTool>()
    //  .WithTools<SampleLlmTool>()
    //  .WithTools<ToolManagement>();

    // Add memory caching for better performance
    builder.Services.AddMemoryCache();

    // Add health checks for the new services
    builder.Services.AddHealthChecks()
        .AddCheck<DynamicToolHealthCheck>("dynamic-tools");

    // builder.Services.AddOpenTelemetry()
    //     .WithTracing(b => b.AddSource("*")
    //         .AddAspNetCoreInstrumentation()
    //         .AddHttpClientInstrumentation())
    //     .WithMetrics(b => b.AddMeter("*")
    //         .AddAspNetCoreInstrumentation()
    //         .AddHttpClientInstrumentation())
    //     .WithLogging()
    //     .UseOtlpExporter();

    var app = builder.Build();

    // Must run before anything that reads Request.Scheme/Host (auth challenge, URL building) so the
    // cluster ingress's X-Forwarded-Proto=https is applied. See ForwardedHeadersOptions above.
    app.UseForwardedHeaders();

    app.UseOctoApiVersioningAndDocumentation();

    app.MapObservability();

    // Authenticate every MCP request. Health/metrics (MapObservability) stay anonymous; the MCP transport
    // below is gated by the policy. The file-transfer controller checks the same policy itself and also accepts a
    // one-time transfer key, so it is anonymous at the routing level.
    app.UseAuthentication();
    // Agent tokens (octo_agent) are refused with 403 AgentTokenNotAccepted before the controllers' own policies can answer
    // with a plain 403; the MCP endpoints are marked AllowAgentTokens (UseOctoTenantAuthorization repeats the check).
    app.UseOctoAgentTokenRefusal();
    app.UseAuthorization();
    // Validate the route {tenantId} against the token's tenant claim. Client-credentials service
    // tokens without a user 'sub' (AiWorker via IMcpTokenIssuer, mesh-adapter via
    // ServiceAccountConfiguration) are skipped by design — service-to-service access.
    // AB#9188: the default cross-tenant entry for the AI service's client counts only for a system-tenant token.
    app.UseAiServiceClientTenantGuard();
    app.UseOctoTenantAuthorization();

    // The two MCP endpoints, with tenant routing and tenantless. AB#5032: the policy adds the scope requirement on top
    // of "authenticated". AB#6054: they are the only OctoMesh endpoints that accept agent tokens (.AllowAgentTokens());
    // UseOctoTenantAuthorization() refuses agent tokens everywhere else with 403 AgentTokenNotAccepted.
    app.MapOctoMcpEndpoints();

    // Log startup information
    var dynamicToolOptions = app.Services.GetRequiredService<IOptions<DynamicToolOptions>>().Value;
    logger.Info("OctoMesh MCP Service starting with configuration:");
    logger.Info("- Dynamic tool generation: {Enabled}", dynamicToolOptions.EnableDynamicToolGeneration);
    logger.Info("- Tool statistics: {Enabled}", dynamicToolOptions.EnableToolStatistics);
    logger.Info("- Query page size: default {Default}, max {Max}", dynamicToolOptions.GetEffectiveDefaultQueryLimit(),
        dynamicToolOptions.GetEffectiveMaxQueryResultLimit());
    if (dynamicToolOptions.MaxQueryResultLimit > DynamicToolOptions.MaxPageSize)
    {
        logger.Warn("DynamicTools:MaxQueryResultLimit {Configured} exceeds the platform maximum of {Max} and is ignored",
            dynamicToolOptions.MaxQueryResultLimit, DynamicToolOptions.MaxPageSize);
    }
    logger.Info("- Association tree: max depth {Depth}, node budget {Nodes}",
        dynamicToolOptions.GetEffectiveMaxAssociationTreeDepth(), dynamicToolOptions.GetEffectiveMaxAssociationTreeNodes());
    if (!dynamicToolOptions.IsMaxAssociationTreeNodesValid())
    {
        logger.Warn("DynamicTools:MaxAssociationTreeNodes {Configured} is outside 1..{Ceiling} and is ignored; " +
                    "the default of {Default} applies", dynamicToolOptions.MaxAssociationTreeNodes,
            DynamicToolOptions.MaxAssociationTreeNodesCeiling, DynamicToolOptions.DefaultMaxAssociationTreeNodes);
    }
    logger.Info("- Runtime aggregation bound: at most {Entities} entities, {Groups} groups",
        dynamicToolOptions.GetEffectiveMaxAggregationEntities(), dynamicToolOptions.GetEffectiveMaxAggregationGroups());
    if (dynamicToolOptions.MaxAggregationEntityCount > 0)
    {
        logger.Warn("DynamicTools:MaxAggregationEntityCount is deprecated; use {Setting}. Configured {Configured}, " +
                    "effective {Effective}", DynamicToolOptions.MaxAggregationEntitiesKey,
            dynamicToolOptions.MaxAggregationEntityCount, dynamicToolOptions.GetEffectiveMaxAggregationEntities());
    }
    logger.Info("- Preload models: {Models}", string.Join(", ", dynamicToolOptions.PreloadModels));

    app.MapControllerRoute(
        "default",
        "{controller}/{action=Index}/{id?}");

    await app.RunAsync();
}
catch (Exception ex)
{
    //NLog: catch setup errors
    logger.Error(ex, "Stopped program because of exception");
    throw;
}
finally
{
    // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
    LogManager.Shutdown();
}