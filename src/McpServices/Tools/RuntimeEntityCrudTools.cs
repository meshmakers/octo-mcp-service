using System.ComponentModel;
using System.Text.Json;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Infrastructure.Services;
using ModelContextProtocol.Server;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using CkTypeAssociationDirectionDto = Meshmakers.Octo.Backend.McpServices.Models.CkTypeAssociationDirectionDto;
using FieldFilterDto = Meshmakers.Octo.Backend.McpServices.Models.Filters.FieldFilterDto;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     CRUD operations for Runtime Model of OctoMesh
/// </summary>
[McpServerToolType]
public sealed class RuntimeEntityCrudTools
{
    /// <summary>
    ///     Paging rules appended to the description of every entity query tool (AB#8904).
    /// </summary>
    internal const string PagingDescription =
        " Returns one page: without a page size (limit/take) the default is 100, the maximum is 1000 (an installation " +
        "may configure lower values; the result's paging block reports the applied take and maxTake) and a larger " +
        "page size is refused (never silently capped). The paging block also says whether more items may exist " +
        "(hasMore) and gives nextSkip; pass it as the offset/skip argument of the next call to fetch the next page.";

    private const string LimitDescription =
        "Page size: maximum number of entities to return (default 100, maximum 1000 unless configured lower; a larger value is refused).";

    private const string OffsetDescription =
        "Number of entities to skip (default 0). Use the nextSkip value of the previous result's paging block to " +
        "fetch the next page.";

    /// <summary>
    ///     Query entities of any CK type with optional filters
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID (e.g., 'EnergyCommunity-1.0.0/Customer-1')</param>
    /// <param name="filters">
    ///     Optional filters - can be:
    ///     1. Simple JSON string for equality filters: {"contact.firstName": "Gerald", "contact.lastName": "Lochner"}
    ///     2. Complex EntityFilterDto object for advanced filtering with operators
    /// </param>
    /// <param name="attributePaths">Optional list of attribute paths to include in the response. If null, all attributes are returned.</param>
    /// <param name="limit">Page size (default 100 = DynamicTools:DefaultQueryLimit, maximum 1000; larger is refused)</param>
    /// <param name="offset">Number of results to skip (paging)</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Query results with entity data</returns>
    [McpServerTool(Name = "query_entities")]
    [Description(
        "Query entities of any Construction Kit type with optional filters. For simple equality filters, pass a JSON object like {\"FirstName\": \"Gerald\", \"LastName\": \"Lochner\"}. For complex filters with operators, use the EntityFilterDto format. Use attributePaths to request only specific attributes and reduce response size." +
        PagingDescription)]
    public static async Task<QueryEntitiesResponse> QueryEntities(
        McpServer server,
        string ckTypeId,
        FieldFilterCriteriaDto? filters = null,
        List<string>? attributePaths = null,
        [Description(LimitDescription)] int? limit = null,
        [Description(OffsetDescription)] int? offset = null,
        string? tenantId = null)
    {
        // AB#8904: default page size 100, a limit above the maximum (1000) is refused before any engine query.
        var (paging, pagingError) = QueryPaging.Resolve(server, limit, offset, "limit", "offset");
        if (paging == null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = pagingError, CkTypeId = ckTypeId };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new QueryEntitiesResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                CkTypeId = ckTypeId
            };
        }

        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();
        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;

        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = type.Error, CkTypeId = ckTypeId };
        }

        var rtTypeId = type.RtCkId;
        // AB#8043: a Hidden attribute is never filtered on (any operator, IsNull included: it would tell whether it is
        // set). Checked first, so an attribute that is both Hidden and Secret gets the Hidden code.
        var secretUsage = AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId, rtTypeId,
                              AllFilterUsages(filters))
                          ?? SecretAttributePaths.FindNotQueryableUsage(ckCacheService, resolvedTenantId, rtTypeId,
                              SecretRelevantFilterUsages(filters));
        if (secretUsage != null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = secretUsage, CkTypeId = ckTypeId };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            await tenantRepository.GetCkTypeGraphAsync(new RtCkId<CkTypeId>(rtTypeId));

            // Build query operation
            var queryOperation = RtEntityQueryOptions.Create();


            // Parse filters if provided
            if (filters != null)
            {
                if (filters.Operator == LogicalOperatorDto.Or)
                {
                    queryOperation = RtEntityQueryOptions.Create(LogicalOperators.Or);
                }

                BuildTypedFilters(filters, queryOperation);
            }

            var results = await tenantRepository.GetRtEntitiesByTypeAsync(
                session,
                new RtCkId<CkTypeId>(rtTypeId),
                queryOperation,
                paging.Skip,
                paging.Take);

            var entities = results.Items.Select(e =>
                    rtEntityToDtoMapper.ConvertToDto(resolvedTenantId, e, AttributeValueResolveFlags.ResolveEnumsToNames))
                .ToList();

            // Filter attributes if attributePaths is specified
            if (attributePaths is { Count: > 0 })
            {
                var pathSet = new HashSet<string>(attributePaths, StringComparer.OrdinalIgnoreCase);
                foreach (var entity in entities)
                {
                    FilterAttributes(entity, pathSet);
                }
            }

            return new QueryEntitiesResponse
            {
                IsSuccess = true,
                CkTypeId = ckTypeId,
                TotalCount = results.TotalCount,
                ReturnedCount = entities.Count,
                Entities = entities,
                Paging = paging.ToInfo(entities.Count, results.TotalCount)
            };
        }
        catch (Exception ex)
        {
            return new QueryEntitiesResponse
            {
                IsSuccess = false,
                ErrorMessage = DescribeQueryException(ex),
                CkTypeId = ckTypeId
            };
        }
    }

    /// <summary>
    ///     Query entities with simple filters for Claude compatibility
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID (e.g., 'EnergyCommunity/Customer')</param>
    /// <param name="simpleFilters">Simple filters as a JSON array (e.g., [{attributePath: "FirstName", value: "Gerald"}, {attributePath: "LastName", value: "Lochner"}])</param>
    /// <param name="attributePaths">Optional list of attribute paths to include in the response (e.g., ["Name", "ControlType", "States.Name"]). If null, all attributes are returned. Use this to reduce response size.</param>
    /// <param name="limit">Page size (default 100 = DynamicTools:DefaultQueryLimit, maximum 1000; larger is refused)</param>
    /// <param name="offset">Number of results to skip (paging)</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Query results with entity data</returns>
    [McpServerTool(Name = "query_entities_simple")]
    [Description(
        "Query entities with simple equality filters - optimized for Claude. Pass filters as a JSON object where keys are field names and values are the exact values to match. Use attributePaths to request only specific attributes and reduce response size (e.g., [\"Name\", \"ControlType\", \"States.Name\"])." +
        PagingDescription)]
    public static async Task<QueryEntitiesResponse> QueryEntitiesSimple(
        McpServer server,
        string ckTypeId,
        List<SimpleFilterDto>? simpleFilters = null,
        List<string>? attributePaths = null,
        [Description(LimitDescription)] int? limit = null,
        [Description(OffsetDescription)] int? offset = null,
        string? tenantId = null)
    {
        // AB#8904: default page size 100, a limit above the maximum (1000) is refused before any engine query.
        var (paging, pagingError) = QueryPaging.Resolve(server, limit, offset, "limit", "offset");
        if (paging == null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = pagingError, CkTypeId = ckTypeId };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new QueryEntitiesResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                CkTypeId = ckTypeId
            };
        }

        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();
        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;

        // Simple filters are equality filters, which a Secret attribute never supports (AB#5543).
        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = type.Error, CkTypeId = ckTypeId };
        }

        var rtTypeId = type.RtCkId;
        var simpleUsages = (simpleFilters ?? [])
            .Select(f => ((string?)f.AttributePath, "filter operator 'Equals'")).ToList();
        var secretUsage = AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId, rtTypeId, simpleUsages)
                          ?? SecretAttributePaths.FindNotQueryableUsage(ckCacheService, resolvedTenantId, rtTypeId,
                              simpleUsages);
        if (secretUsage != null)
        {
            return new QueryEntitiesResponse { IsSuccess = false, ErrorMessage = secretUsage, CkTypeId = ckTypeId };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            await tenantRepository.GetCkTypeGraphAsync(new RtCkId<CkTypeId>(rtTypeId));

            var queryOperation = BuildFilter(simpleFilters);

            var results = await tenantRepository.GetRtEntitiesByTypeAsync(
                session,
                new RtCkId<CkTypeId>(rtTypeId),
                queryOperation,
                paging.Skip,
                paging.Take);

            var entities = results.Items.Select(e =>
                    rtEntityToDtoMapper.ConvertToDto(resolvedTenantId, e, AttributeValueResolveFlags.ResolveEnumsToNames))
                .ToList();

            // Filter attributes if attributePaths is specified
            if (attributePaths is { Count: > 0 })
            {
                var pathSet = new HashSet<string>(attributePaths, StringComparer.OrdinalIgnoreCase);
                foreach (var entity in entities)
                {
                    FilterAttributes(entity, pathSet);
                }
            }

            return new QueryEntitiesResponse
            {
                IsSuccess = true,
                CkTypeId = ckTypeId,
                TotalCount = results.TotalCount,
                ReturnedCount = entities.Count,
                Entities = entities,
                Paging = paging.ToInfo(entities.Count, results.TotalCount)
            };
        }
        catch (Exception ex)
        {
            return new QueryEntitiesResponse
            {
                IsSuccess = false,
                ErrorMessage = DescribeQueryException(ex),
                CkTypeId = ckTypeId
            };
        }
    }

    /// <summary>
    ///     Translates a low-level engine query exception into an actionable message for the AI client.
    ///     A field filter that targets a Record-typed attribute directly (e.g. <c>Vendor</c>) throws an
    ///     <see cref="InvalidCastException" /> deep in the query engine (it tries to cast the scalar
    ///     comparison value to <c>RtRecord</c>). Record sub-path filtering with dot notation IS supported,
    ///     so rewrite that failure into a hint to filter a record sub-field instead. Every other exception
    ///     message passes through unchanged.
    /// </summary>
    /// <param name="ex">The exception thrown while building or executing the query.</param>
    /// <returns>An actionable error message for the tool response.</returns>
    internal static string DescribeQueryException(Exception ex)
    {
        var secretError = SecretErrors.TryDescribe(ex);
        if (secretError != null)
        {
            return secretError;
        }

        if (ex.Message.Contains("RtRecord", StringComparison.Ordinal))
        {
            return "Cannot filter on a Record attribute directly — a Record attribute holds a composite " +
                   "object, not a scalar value. Filter on a record sub-field using dot notation instead, " +
                   "e.g. 'Vendor.CompanyName' or 'Vendor.LastName'. (engine: " + ex.Message + ")";
        }

        return ex.Message;
    }

    /// <summary>
    ///     Get a single entity by its runtime ID
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID</param>
    /// <param name="rtId">Runtime entity ID</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Entity data or null if not found</returns>
    [McpServerTool(Name = "get_entity_by_id")]
    [Description("Get a single entity by its runtime ID")]
    public static async Task<GetEntityResponse> GetEntityById(
        McpServer server,
        string ckTypeId,
        string rtId,
        string? tenantId = null)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new GetEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                TypeId = ckTypeId
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        var type = await ResolveCkTypeAsync(server.Services!.GetRequiredService<ICkCacheService>(),
            tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new GetEntityResponse { IsSuccess = false, ErrorMessage = type.Error, TypeId = ckTypeId };
        }

        var rtTypeId = type.RtCkId;

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            var rtEntityId = new RtEntityId(new RtCkId<CkTypeId>(rtTypeId),
                new OctoObjectId(rtId));

            var entity = await tenantRepository.GetRtEntityByRtIdAsync(session, rtEntityId);

            // AB#10492: an entity stored as another type of the collection is not found under this one.
            if (entity == null || !StoredTypeCheck.IsStoredAs(entity,
                    server.Services!.GetRequiredService<ICkCacheService>(), tenantRepository.TenantId,
                    rtEntityId.CkTypeId))
            {
                throw new ArgumentException($"Entity with ID '{rtId}' not found in type '{ckTypeId}'");
            }

            return new GetEntityResponse
            {
                IsSuccess = true,
                TypeId = ckTypeId,
                Entity = rtEntityToDtoMapper.ConvertToDto(tenantRepository.TenantId, entity,
                    AttributeValueResolveFlags.ResolveEnumsToNames)
            };
        }
        catch (Exception ex)
        {
            return new GetEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                TypeId = ckTypeId
            };
        }
    }

    /// <summary>
    ///     Create a new entity of the specified CK type
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID</param>
    /// <param name="entityData">
    ///     JSON formated an array of attribute path and value to be updated.
    ///     For example,  [{attributePath: 'contact.test', value: 'test'}]
    /// </param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Created entity with runtime ID</returns>
    /// <remarks>
    ///     Secret attributes (AB#5543) are not written here: this tool is medium risk, and setting a secret is
    ///     high risk. A non-empty value for a Secret attribute is refused with a pointer to
    ///     <c>set_entity_secrets</c>; <c>null</c>, <c>""</c> or the read marker <c>{ "isSet": … }</c> are ignored
    ///     (= "not set").
    /// </remarks>
    [McpServerTool(Name = "create_entity")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Create a new entity of specified Construction Kit type. Secret attributes cannot be set here: a non-empty " +
        "value for a Secret attribute is refused — create the entity without it, then call set_entity_secrets " +
        "(high risk), or use create_entity_with_secrets (high risk) when the type has a required secret. null, " +
        "\"\" or an echoed {\"isSet\": …} marker for a Secret attribute are ignored. A type whose static CK method " +
        "replaces the generic create is refused with error code GENERIC_CREATE_REPLACED_BY_METHOD (errorParameters " +
        "ckTypeId and methodId): create such entities by calling that method instead. System.Ai KnowledgePage and " +
        "KnowledgePageVersion are refused with error code GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL (errorParameters " +
        "ckTypeId and tool): write knowledge pages with knowledge_upsert_page. " +
        "System.Ai AiAgentConfig and AiQuotaLimit are refused with GENERIC_WRITE_REFUSED_AI_CONFIGURATION (errorParameters ckTypeId): change them in Studio or through GraphQL.")]
    public static Task<CreateEntityResponse> CreateEntity(
        McpServer server,
        string ckTypeId,
        List<AttributeUpdateItem> entityData,
        string? tenantId = null)
    {
        return CreateCoreAsync(server, ckTypeId, entityData ?? [], null, tenantId);
    }

    /// <summary>
    ///     Creates an entity together with its Secret attributes in one insert (AB#5543). High risk: the caller
    ///     hands credentials to the platform. Needed for CK types with a <i>required</i> secret, which the
    ///     engine refuses to insert without a value (rule engine message 2), so <c>create_entity</c> +
    ///     <c>set_entity_secrets</c> cannot create them.
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID</param>
    /// <param name="entityData">Non-secret attributes, same rules as <c>create_entity</c></param>
    /// <param name="secrets">Secret attribute paths and their non-empty string values</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>The created entity; Secret attributes appear only as <c>secretIsSet</c>.</returns>
    [McpServerTool(Name = "create_entity_with_secrets")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Create a new entity together with its Secret attributes (value type SECRET, e.g. passwords, API keys) in " +
        "one insert. HIGH RISK. Use it for CK types with a required secret, which create_entity cannot create. " +
        "'entityData' holds the non-secret attributes (same rules as create_entity; secret values there are " +
        "refused); each entry in 'secrets' must target a Secret attribute with a non-empty string value (any " +
        "non-empty string is an ordinary value — '<...>' or 'TODO_SET_*' have no special meaning). Values are " +
        "encrypted server-side and are never returned — the response shows secretIsSet only. A type whose static CK " +
        "method replaces the generic create is refused with error code GENERIC_CREATE_REPLACED_BY_METHOD " +
        "(errorParameters ckTypeId and methodId) and nothing is written: create such entities by calling that method. " +
        "System.Ai KnowledgePage and KnowledgePageVersion are refused with GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL. " +
        "System.Ai AiAgentConfig and AiQuotaLimit are refused with GENERIC_WRITE_REFUSED_AI_CONFIGURATION (errorParameters ckTypeId): change them in Studio or through GraphQL.")]
    public static Task<CreateEntityResponse> CreateEntityWithSecrets(
        McpServer server,
        [Description("Construction Kit type ID of the new entity.")] string ckTypeId,
        [Description(
            "Non-secret attributes: [{attributePath: 'Name', value: 'smtp'}]. Secret values are refused here — " +
            "put them into 'secrets'.")]
        List<AttributeUpdateItem>? entityData = null,
        [Description(
            "Secret values to set: [{attributePath: 'Password', value: '<new secret>'}]. Only Secret attributes " +
            "are accepted; at least one entry is required.")]
        List<AttributeUpdateItem>? secrets = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (secrets == null || secrets.Count == 0)
        {
            return Task.FromResult(new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = "Provide at least one entry in 'secrets'. Use create_entity to create an entity " +
                               "without secrets.",
                CkTypeId = ckTypeId
            });
        }

        return CreateCoreAsync(server, ckTypeId, entityData ?? [], secrets, tenantId);
    }

    private static async Task<CreateEntityResponse> CreateCoreAsync(
        McpServer server,
        string ckTypeId,
        List<AttributeUpdateItem> entityData,
        List<AttributeUpdateItem>? secrets,
        string? tenantId)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                CkTypeId = ckTypeId
            };
        }

        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        // AB#7553: accept the runtime id as well as the full id from get_type_schema; the refusal, the secret
        // classification and the engine calls below each need one consistent spelling.
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new CreateEntityResponse { IsSuccess = false, ErrorMessage = type.Error, CkTypeId = ckTypeId };
        }

        var fullCkTypeId = type.FullId;
        var rtTypeId = type.RtCkId;

        // AB#8568: knowledge pages and versions are written only through the knowledge tools (guard + version).
        var knowledgeRefusal = KnowledgeWriteRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId, rtTypeId,
            KnowledgeWriteRefusal.Operation.Create);
        if (knowledgeRefusal != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = knowledgeRefusal.Value.Message,
                ErrorCode = KnowledgeWriteRefusal.Code,
                ErrorParameters = knowledgeRefusal.Value.Parameters,
                CkTypeId = ckTypeId
            };
        }

        // AI quotas and agent configuration are not written over the generic tools (AiConfigurationWriteRefusal).
        var aiConfigurationRefusal = AiConfigurationWriteRefusal.TryGetRefusal(ckCacheService,
            tenantRepository.TenantId, rtTypeId);
        if (aiConfigurationRefusal != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = aiConfigurationRefusal.Value.Message,
                ErrorCode = AiConfigurationWriteRefusal.Code,
                ErrorParameters = aiConfigurationRefusal.Value.Parameters,
                CkTypeId = ckTypeId
            };
        }

        // The generic create is replaced by a CK method: refuse BEFORE anything is written (no entity, no secret).
        var refusal = GenericCreateRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId, fullCkTypeId);
        if (refusal != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = refusal.Value.Message,
                ErrorCode = GenericCreateRefusal.Code,
                ErrorParameters = refusal.Value.Parameters,
                CkTypeId = ckTypeId
            };
        }

        // AB#8043: Hidden / MethodOnly attributes and the identity-owned User fields are never written generically
        // (ReadOnly is allowed on create). Checked before anything is written, secrets included.
        var accessError = AttributeAccessGuard.FindNotWritable(ckCacheService, tenantRepository.TenantId, rtTypeId,
            entityData.Concat(secrets ?? []).Select(i => i.AttributePath), isCreate: true);
        if (accessError != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = accessError,
                ErrorCode = AttributeAccessGuard.NotWritableCode,
                CkTypeId = ckTypeId
            };
        }

        var secretError = PrepareSecretAwareWrites(ckCacheService, tenantRepository.TenantId,
            rtTypeId, entityData, SecretWritePolicy.RefuseSecretValues,
            out var effectiveData);
        if (secretError == null && secrets != null)
        {
            secretError = PrepareSecretAwareWrites(ckCacheService, tenantRepository.TenantId,
                rtTypeId, secrets, SecretWritePolicy.SecretValuesOnly, out var effectiveSecrets);
            effectiveData.AddRange(effectiveSecrets);
        }

        if (secretError != null)
        {
            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = secretError,
                CkTypeId = ckTypeId
            };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            // Create transient entity
            var entity = await tenantRepository.CreateTransientRtEntityAsync(new CkId<CkTypeId>(fullCkTypeId));

            Assign(entity, ckCacheService, tenantRepository.TenantId, effectiveData);

            // AB#8043 (AB#8049 for MCP): a stored query whose paths reach a Hidden attribute is not stored.
            var storedQueryError =
                AttributeAccessGuard.FindHiddenStoredQueryPath(ckCacheService, tenantRepository.TenantId, entity);
            if (storedQueryError != null)
            {
                await session.AbortTransactionAsync();
                return new CreateEntityResponse
                {
                    IsSuccess = false,
                    ErrorMessage = storedQueryError,
                    ErrorCode = AttributeAccessGuard.NotQueryableCode,
                    CkTypeId = ckTypeId
                };
            }

            // Insert entity
            await tenantRepository.InsertOneRtEntityAsync(session, new RtCkId<CkTypeId>(rtTypeId), entity);
            await session.CommitTransactionAsync();

            return new CreateEntityResponse
            {
                IsSuccess = true,
                CkTypeId = ckTypeId,
                RtId = entity.RtId.ToString(),
                Entity = rtEntityToDtoMapper.ConvertToDto(tenantRepository.TenantId, entity,
                    AttributeValueResolveFlags.ResolveEnumsToNames)
            };
        }
        catch (Exception ex)
        {
            await session.AbortTransactionAsync();

            return new CreateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                CkTypeId = ckTypeId
            };
        }
    }

    /// <summary>
    ///     Update an existing entity
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="rtId">The runtime ID of the entity to update</param>
    /// <param name="ckTypeId">The Construction Kit Type ID of the entity</param>
    /// <param name="entityData">
    ///     JSON formated an array of attribute path and value to be updated.
    ///     For example,  [{attributePath: 'contact.test', value: 'test'}]
    /// </param>
    /// <param name="expectedVersion">
    ///     Optional optimistic-lock token. When present and the stored <c>RtVersion</c>
    ///     does not match, the call returns <c>IsSuccess=false</c> + <c>IsConflict=true</c>
    ///     with the current <c>RtVersion</c> and entity payload — no write happens.
    /// </param>
    /// <param name="clearSecretAttributes">
    ///     Optional names of Secret attributes to clear (camelCase or PascalCase). Clearing a required
    ///     secret is refused by the engine.
    /// </param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Updated entity</returns>
    /// <remarks>
    ///     Secret attributes (AB#5543): setting a value is refused (use the high-risk <c>set_entity_secrets</c>);
    ///     <c>null</c>, <c>""</c> or the read marker leave the stored secret unchanged; clearing is explicit via
    ///     <paramref name="clearSecretAttributes" />.
    /// </remarks>
    [McpServerTool(Name = "update_entity")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Update an existing entity with new data. Secret attributes: a non-empty value is refused — use " +
        "set_entity_secrets (high risk) to set or rotate a secret; null, \"\" or an echoed {\"isSet\": …} marker " +
        "leave the stored secret unchanged; use clearSecretAttributes to clear an optional secret. Secret values " +
        "are never returned — entities show secretIsSet instead. System.Ai KnowledgePage and KnowledgePageVersion are " +
        "refused with error code GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL (errorParameters ckTypeId and tool): change " +
        "pages with knowledge_upsert_page, knowledge_set_status, knowledge_restore_version or knowledge_link. " +
        "System.Ai AiAgentConfig and AiQuotaLimit are refused with GENERIC_WRITE_REFUSED_AI_CONFIGURATION (errorParameters ckTypeId): change them in Studio or through GraphQL.")]
    public static Task<UpdateEntityResponse> UpdateEntity(
        McpServer server, string rtId, string ckTypeId, List<AttributeUpdateItem> entityData,
        [Description(
            "Optional optimistic-lock token. Pass the RtVersion the caller read with the entity. " +
            "If the server's current RtVersion differs, the write is refused and the response " +
            "carries IsConflict=true plus the current RtVersion + Entity so the caller can " +
            "rebase. Omit to skip the check (last-write-wins).")]
        ulong? expectedVersion = null,
        [Description(
            "Optional names of Secret attributes to clear (camelCase or PascalCase, e.g. [\"password\"]). " +
            "Clearing a required secret, a non-secret attribute, or setting and clearing the same secret is refused.")]
        List<string>? clearSecretAttributes = null,
        string? tenantId = null)
    {
        return UpdateCoreAsync(server, rtId, ckTypeId, entityData ?? [], clearSecretAttributes, expectedVersion,
            tenantId, SecretWritePolicy.RefuseSecretValues);
    }

    /// <summary>
    ///     Sets, rotates or clears Secret attributes of an existing entity (AB#5543). High risk: the caller
    ///     hands a credential to the platform. Values are encrypted by the engine and never returned.
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="rtId">The runtime ID of the entity</param>
    /// <param name="ckTypeId">The Construction Kit Type ID of the entity</param>
    /// <param name="secrets">Secret attribute paths and their new non-empty string values</param>
    /// <param name="clearSecretAttributes">Optional names of Secret attributes to clear</param>
    /// <param name="expectedVersion">Optional optimistic-lock token (see <c>update_entity</c>)</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>The updated entity; Secret attributes appear only as <c>secretIsSet</c>.</returns>
    [McpServerTool(Name = "set_entity_secrets")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Set, rotate or clear Secret attributes (value type SECRET, e.g. passwords, API keys, client secrets) of " +
        "an existing entity. HIGH RISK. Each entry in 'secrets' must target a Secret attribute (dot notation " +
        "through records, e.g. 'Endpoints.Token') with a non-empty string value (any non-empty string is an " +
        "ordinary value; use clearSecretAttributes to clear). Other attributes are never touched. " +
        "Values are encrypted server-side and are never returned — the response shows secretIsSet only. System.Ai " +
        "KnowledgePage and KnowledgePageVersion are refused with GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL. " +
        "System.Ai AiAgentConfig and AiQuotaLimit are refused with GENERIC_WRITE_REFUSED_AI_CONFIGURATION (errorParameters ckTypeId): change them in Studio or through GraphQL.")]
    public static Task<UpdateEntityResponse> SetEntitySecrets(
        McpServer server,
        [Description("Runtime ID (24-hex) of the entity.")] string rtId,
        [Description("Construction Kit type ID of the entity.")] string ckTypeId,
        [Description(
            "Secret values to set: [{attributePath: 'Password', value: '<new secret>'}]. Only Secret attributes " +
            "are accepted.")]
        List<AttributeUpdateItem>? secrets = null,
        [Description("Optional names of Secret attributes to clear (camelCase or PascalCase).")]
        List<string>? clearSecretAttributes = null,
        [Description("Optional optimistic-lock token (the RtVersion read with the entity).")]
        ulong? expectedVersion = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if ((secrets == null || secrets.Count == 0) && (clearSecretAttributes == null || clearSecretAttributes.Count == 0))
        {
            return Task.FromResult(new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = "Provide at least one entry in 'secrets' or 'clearSecretAttributes'.",
                TypeId = ckTypeId,
                RtId = rtId
            });
        }

        return UpdateCoreAsync(server, rtId, ckTypeId, secrets ?? [], clearSecretAttributes, expectedVersion,
            tenantId, SecretWritePolicy.SecretValuesOnly);
    }

    private static async Task<UpdateEntityResponse> UpdateCoreAsync(
        McpServer server, string rtId, string ckTypeId, List<AttributeUpdateItem> entityData,
        List<string>? clearSecretAttributes, ulong? expectedVersion, string? tenantId, SecretWritePolicy policy)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                TypeId = ckTypeId,
                RtId = rtId
            };
        }

        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        // AB#7553: accept the runtime id as well as the full id from get_type_schema.
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = type.Error,
                TypeId = ckTypeId,
                RtId = rtId
            };
        }

        var rtTypeId = type.RtCkId;

        // AB#8568: knowledge pages and versions are written only through the knowledge tools. Checked before the session
        // is opened; the actual type of the stored entity is checked again below (a base type can name a page).
        var knowledgeRefusal = KnowledgeWriteRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId, rtTypeId,
            KnowledgeWriteRefusal.Operation.Update);
        if (knowledgeRefusal != null)
        {
            return KnowledgeUpdateRefusal(knowledgeRefusal.Value, ckTypeId, rtId);
        }

        var aiConfigurationRefusal = AiConfigurationWriteRefusal.TryGetRefusal(ckCacheService,
            tenantRepository.TenantId, rtTypeId);
        if (aiConfigurationRefusal != null)
        {
            return KnowledgeUpdateRefusal(aiConfigurationRefusal.Value, ckTypeId, rtId, AiConfigurationWriteRefusal.Code);
        }

        // AB#8043: Hidden / MethodOnly / ReadOnly attributes and the identity-owned User fields are never written by an
        // update (clearing a secret is a write too). Checked before the session is opened.
        var accessError = AttributeAccessGuard.FindNotWritable(ckCacheService, tenantRepository.TenantId, rtTypeId,
            entityData.Select(i => i.AttributePath).Concat(clearSecretAttributes ?? []), isCreate: false);
        if (accessError != null)
        {
            return new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = accessError,
                TypeId = ckTypeId,
                RtId = rtId
            };
        }

        var secretError = PrepareSecretAwareWrites(ckCacheService, tenantRepository.TenantId, rtTypeId,
            entityData, policy, out var effectiveData);
        if (secretError != null)
        {
            return new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = secretError,
                TypeId = ckTypeId,
                RtId = rtId
            };
        }

        var clearList = clearSecretAttributes?
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => SecretAttributePaths.NormaliseTopLevelName(ckCacheService, tenantRepository.TenantId,
                rtTypeId, n.Trim()))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();
        try
        {
            var rtEntityId = new RtEntityId(rtTypeId, OctoObjectId.Parse(rtId));
            // Get existing entity
            var existingEntity = await tenantRepository.GetRtEntityByRtIdAsync(session, rtEntityId);
            // AB#10492: an entity stored as another type answers exactly like an unknown id (no existence oracle).
            if (existingEntity == null || !StoredTypeCheck.IsStoredAs(existingEntity, ckCacheService,
                    tenantRepository.TenantId, rtEntityId.CkTypeId))
            {
                throw new ArgumentException(
                    $"Entity with ID '{rtId}' not found in type '{ckTypeId}'");
            }

            // AB#8043: the entity may be of a type derived from the requested one; judge the write against its actual type
            // too (a derived type can declare further protected attributes, and the identity-owned fields are User's).
            var actualTypeId = existingEntity.CkTypeId?.ToString();
            var actualKnowledgeRefusal = KnowledgeWriteRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId,
                actualTypeId, KnowledgeWriteRefusal.Operation.Update);
            if (actualKnowledgeRefusal != null)
            {
                await session.AbortTransactionAsync();
                return KnowledgeUpdateRefusal(actualKnowledgeRefusal.Value, ckTypeId, rtId);
            }

            var actualAiConfigurationRefusal = AiConfigurationWriteRefusal.TryGetRefusal(ckCacheService,
                tenantRepository.TenantId, actualTypeId);
            if (actualAiConfigurationRefusal != null)
            {
                await session.AbortTransactionAsync();
                return KnowledgeUpdateRefusal(actualAiConfigurationRefusal.Value, ckTypeId, rtId,
                    AiConfigurationWriteRefusal.Code);
            }

            if (actualTypeId != null && actualTypeId != rtTypeId)
            {
                var actualTypeError = AttributeAccessGuard.FindNotWritable(ckCacheService, tenantRepository.TenantId,
                    actualTypeId, entityData.Select(i => i.AttributePath).Concat(clearSecretAttributes ?? []),
                    isCreate: false);
                if (actualTypeError != null)
                {
                    await session.AbortTransactionAsync();
                    return new UpdateEntityResponse
                    {
                        IsSuccess = false,
                        ErrorMessage = actualTypeError,
                        TypeId = ckTypeId,
                        RtId = rtId
                    };
                }
            }

            // Optimistic-lock gate. Abort *inside* the transaction (so any reads we already
            // did roll back cleanly) and surface the current row to the caller — they get
            // enough to decide retry-with-merge without a second round-trip.
            if (expectedVersion.HasValue && existingEntity.RtVersion != expectedVersion.Value)
            {
                await session.AbortTransactionAsync();
                return new UpdateEntityResponse
                {
                    IsSuccess = false,
                    IsConflict = true,
                    CurrentRtVersion = existingEntity.RtVersion,
                    TypeId = ckTypeId,
                    RtId = rtId,
                    Entity = rtEntityToDtoMapper.ConvertToDto(tenantRepository.TenantId, existingEntity,
                        AttributeValueResolveFlags.ResolveEnumsToNames),
                    ErrorMessage =
                        $"Stale expected_version: caller had {expectedVersion.Value}, current is {existingEntity.RtVersion}."
                };
            }

            Assign(existingEntity, ckCacheService, tenantRepository.TenantId, effectiveData);

            // AB#8043: the effective stored query (update over the stored entity) must not reach a Hidden attribute.
            var storedQueryError = AttributeAccessGuard.FindHiddenStoredQueryPath(ckCacheService,
                tenantRepository.TenantId, existingEntity);
            if (storedQueryError != null)
            {
                await session.AbortTransactionAsync();
                return new UpdateEntityResponse
                {
                    IsSuccess = false,
                    ErrorMessage = storedQueryError,
                    TypeId = ckTypeId,
                    RtId = rtId
                };
            }

            // Bump RtVersion explicitly — the engine's Mongo layer does not auto-increment
            // it on update_one (auto-bump lives only on the bulk-mutation path). Without
            // this, the next optimistic-locked update would never see a fresh token and
            // the contract degrades to "lock once and lose forever". Saturate at ulong.MaxValue
            // so the math never throws — an entity reaching 2^64 writes is theoretical only.
            existingEntity.RtVersion = existingEntity.RtVersion == ulong.MaxValue
                ? existingEntity.RtVersion
                : existingEntity.RtVersion + 1;

            if (clearList is { Count: > 0 })
            {
                // Clearing goes through the bulk funnel with an explicit clear list (AB#5532): the rule
                // engine validates the names (messages 21-23) and turns each entry into an explicit null.
                var updateInfo = EntityUpdateInfo<RtEntity>.CreateUpdate(rtEntityId, existingEntity, clearList);
                await tenantRepository.ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>> { updateInfo },
                    new OperationResult());
            }
            else
            {
                // Update entity
                await tenantRepository.UpdateOneRtEntityByIdAsync(session, rtEntityId.CkTypeId, rtEntityId.RtId,
                    existingEntity);
            }

            await session.CommitTransactionAsync();

            // Get updated entity

            using var readSession = await tenantRepository.GetSessionAsync(security.SecurityContext!);
            readSession.StartTransaction();

            var updatedEntity = await tenantRepository.GetRtEntityByRtIdAsync(readSession, rtEntityId);
            await readSession.CommitTransactionAsync();

            if (updatedEntity == null)
            {
                throw McpServerException.EntityNotFound(rtEntityId);
            }

            return new UpdateEntityResponse
            {
                IsSuccess = true,
                TypeId = ckTypeId,
                RtId = rtId,
                CurrentRtVersion = updatedEntity.RtVersion,
                Entity = rtEntityToDtoMapper.ConvertToDto(tenantRepository.TenantId, updatedEntity,
                    AttributeValueResolveFlags.ResolveEnumsToNames)
            };
        }
        catch (Exception ex)
        {
            await session.AbortTransactionAsync();

            return new UpdateEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                TypeId = ckTypeId,
                RtId = rtId
            };
        }
    }

    /// <summary>
    ///     Delete an entity by its runtime ID
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Construction Kit Type ID</param>
    /// <param name="rtId">Runtime entity ID</param>
    /// <param name="expectedVersion">
    ///     Optional optimistic-lock token. When present and the stored <c>RtVersion</c>
    ///     does not match, the call returns <c>IsSuccess=false</c> + <c>IsConflict=true</c>
    ///     with the current <c>RtVersion</c> and entity payload — no delete happens.
    /// </param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Deletion result</returns>
    [McpServerTool(Name = "delete_entity")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Delete an entity by its runtime ID. System.Ai KnowledgePage and KnowledgePageVersion are not deleted over MCP: " +
        "the call is refused with error code GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL (errorParameters ckTypeId, tool " +
        "'none'). Set an unwanted page to Rejected with knowledge_set_status; a person deletes pages outside MCP " +
        "(GraphQL or octo-cli). System.Ai AiAgentConfig and AiQuotaLimit are refused with GENERIC_WRITE_REFUSED_AI_CONFIGURATION (errorParameters ckTypeId): change them in Studio or through GraphQL.")]
    public static async Task<DeleteEntityResponse> DeleteEntity(
        McpServer server,
        string ckTypeId,
        string rtId,
        [Description(
            "Optional optimistic-lock token. Pass the RtVersion the caller read with the entity. " +
            "If the server's current RtVersion differs, the delete is refused and the response " +
            "carries IsConflict=true plus the current RtVersion + Entity so the caller can " +
            "decide whether the entity changed in a way that makes the delete still appropriate.")]
        ulong? expectedVersion = null,
        string? tenantId = null)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new DeleteEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                CkTypeId = ckTypeId,
                RtId = rtId
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        if (type.Error != null)
        {
            return new DeleteEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = type.Error,
                CkTypeId = ckTypeId,
                RtId = rtId
            };
        }

        var rtTypeId = type.RtCkId;

        // AB#8568: knowledge pages and versions are not deleted over MCP (agents set Rejected; a person deletes outside
        // MCP). Checked before the session is opened, and again on the actual type of the stored entity.
        var knowledgeRefusal = KnowledgeWriteRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId, rtTypeId,
            KnowledgeWriteRefusal.Operation.Delete);
        if (knowledgeRefusal != null)
        {
            return KnowledgeDeleteRefusal(knowledgeRefusal.Value, ckTypeId, rtId);
        }

        var aiConfigurationRefusal = AiConfigurationWriteRefusal.TryGetRefusal(ckCacheService,
            tenantRepository.TenantId, rtTypeId);
        if (aiConfigurationRefusal != null)
        {
            return KnowledgeDeleteRefusal(aiConfigurationRefusal.Value, ckTypeId, rtId, AiConfigurationWriteRefusal.Code);
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            // Check if entity exists
            var existingEntity = await tenantRepository.GetRtEntityByRtIdAsync(session,
                new RtEntityId(new RtCkId<CkTypeId>(rtTypeId), new OctoObjectId(rtId)));
            // AB#10492: an entity stored as another type answers exactly like an unknown id (no existence oracle).
            if (existingEntity == null || !StoredTypeCheck.IsStoredAs(existingEntity, ckCacheService,
                    tenantRepository.TenantId, new RtCkId<CkTypeId>(rtTypeId)))
            {
                throw new ArgumentException($"Entity with ID '{rtId}' not found in type '{ckTypeId}'");
            }

            var actualKnowledgeRefusal = KnowledgeWriteRefusal.TryGetRefusal(ckCacheService, tenantRepository.TenantId,
                existingEntity.CkTypeId?.ToString(), KnowledgeWriteRefusal.Operation.Delete);
            if (actualKnowledgeRefusal != null)
            {
                await session.AbortTransactionAsync();
                return KnowledgeDeleteRefusal(actualKnowledgeRefusal.Value, ckTypeId, rtId);
            }

            var actualAiConfigurationRefusal = AiConfigurationWriteRefusal.TryGetRefusal(ckCacheService,
                tenantRepository.TenantId, existingEntity.CkTypeId?.ToString());
            if (actualAiConfigurationRefusal != null)
            {
                await session.AbortTransactionAsync();
                return KnowledgeDeleteRefusal(actualAiConfigurationRefusal.Value, ckTypeId, rtId,
                    AiConfigurationWriteRefusal.Code);
            }

            // Optimistic-lock gate — mirrors update_entity. Same contract: abort the
            // transaction, return current row + version so the caller can decide retry.
            if (expectedVersion.HasValue && existingEntity.RtVersion != expectedVersion.Value)
            {
                await session.AbortTransactionAsync();
                return new DeleteEntityResponse
                {
                    IsSuccess = false,
                    IsConflict = true,
                    CurrentRtVersion = existingEntity.RtVersion,
                    CkTypeId = ckTypeId,
                    RtId = rtId,
                    Entity = rtEntityToDtoMapper.ConvertToDto(tenantRepository.TenantId, existingEntity,
                        AttributeValueResolveFlags.ResolveEnumsToNames),
                    ErrorMessage =
                        $"Stale expected_version: caller had {expectedVersion.Value}, current is {existingEntity.RtVersion}."
                };
            }

            // Delete entity
            await tenantRepository.DeleteOneRtEntityByRtIdAsync(session, new RtCkId<CkTypeId>(rtTypeId),
                new OctoObjectId(rtId), DeleteOptions.Default);
            await session.CommitTransactionAsync();

            return new DeleteEntityResponse
            {
                IsSuccess = true,
                CkTypeId = ckTypeId,
                RtId = rtId
            };
        }
        catch (Exception ex)
        {
            await session.AbortTransactionAsync();

            return new DeleteEntityResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                CkTypeId = ckTypeId,
                RtId = rtId
            };
        }
    }

    /// <summary>
    ///     Navigate associations from a source entity to find related entities
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="ckTypeId">Source Construction Kit Type ID</param>
    /// <param name="rtId">Source Runtime entity ID</param>
    /// <param name="ckRoleId">The construction kit role id to use (e.g., "System/ParentChild")</param>
    /// <param name="direction">The direction of the association to navigate (inbound or outbound)</param>
    /// <param name="targetTypeId">Optional target type ID to filter results</param>
    /// <param name="filters">Optional filters for the target entities as a JSON array (e.g., [{attributePath: "FirstName", value: "Gerald"}, {attributePath: "LastName", value: "Lochner"}])</param>
    /// <param name="attributePaths">Optional list of attribute paths to include in the response. If null, all attributes are returned.</param>
    /// <param name="take">Page size of the related entities (default 100, maximum 1000 unless configured lower; larger is refused)</param>
    /// <param name="skip">Number of related entities to skip (paging)</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Related entities following the association path</returns>
    [McpServerTool(Name = "navigate_associations")]
    [Description(
        "Navigate associations from a source entity to find related entities. Use dot notation for the association path (e.g., 'Facilities.Children'). Optionally filter results by type and/or field values." +
        PagingDescription)]
    public static async Task<NavigateAssociationsResponse> NavigateAssociations(
        McpServer server,
        string ckTypeId,
        string rtId,
        string ckRoleId,
        CkTypeAssociationDirectionDto direction,
        string targetTypeId,
        List<SimpleFilterDto>? filters = null,
        List<string>? attributePaths = null,
        [Description("Page size: maximum number of related entities to return (default 100, maximum 1000 unless configured lower; a larger " +
                     "value is refused).")]
        int? take = null,
        [Description("Number of related entities to skip (default 0). Use the nextSkip value of the previous " +
                     "result's paging block to fetch the next page.")]
        int? skip = null,
        string? tenantId = null)
    {
        // AB#8904: association targets are paged like entity queries (default 100, maximum 1000, refused above).
        var (paging, pagingError) = QueryPaging.Resolve(server, take, skip, "take", "skip");
        if (paging == null)
        {
            return new NavigateAssociationsResponse
            {
                IsSuccess = false,
                ErrorMessage = pagingError,
                OriginCkTypeId = ckTypeId,
                OriginRtId = rtId,
                CkRoleId = ckRoleId,
                TargetTypeId = targetTypeId
            };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new NavigateAssociationsResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                OriginCkTypeId = ckTypeId,
                OriginRtId = rtId,
                CkRoleId = ckRoleId,
                TargetTypeId = targetTypeId
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        // AB#8043: no filter on a Hidden attribute of the target type (or a type derived from it).
        if (filters is { Count: > 0 })
        {
            var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
            await tenantRepository.LoadCacheForTenantAsync(ckCacheService);
            var hiddenUsage = AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId, targetTypeId,
                filters.Select(f => ((string?)f.AttributePath, "filter operator 'Equals'")));
            if (hiddenUsage != null)
            {
                return new NavigateAssociationsResponse
                {
                    IsSuccess = false,
                    ErrorMessage = hiddenUsage,
                    OriginCkTypeId = ckTypeId,
                    OriginRtId = rtId,
                    CkRoleId = ckRoleId,
                    TargetTypeId = targetTypeId
                };
            }
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            // Get the source entity
            var sourceEntityId = new RtEntityId(new RtCkId<CkTypeId>(ckTypeId), new OctoObjectId(rtId));
            var sourceEntity = await tenantRepository.GetRtEntityByRtIdAsync(session, sourceEntityId);

            // AB#10492: a source stored as another type answers exactly like an unknown id (no existence oracle).
            if (sourceEntity == null || !await IsSourceStoredAsAsync(server, tenantRepository, sourceEntity, ckTypeId))
            {
                throw new ArgumentException($"Source entity with ID '{rtId}' not found in type '{ckTypeId}'");
            }

            // Resolve IDs via RtCkId (handles both short and versioned formats)
            var resolvedCkTypeId = new RtCkId<CkTypeId>(ckTypeId);
            var resolvedRoleId = new RtCkId<CkAssociationRoleId>(ckRoleId);
            var resolvedTargetTypeId = new RtCkId<CkTypeId>(targetTypeId);

            var queryOperation = BuildFilter(filters);

            // Handle association
            var associatedResults = await tenantRepository.GetRtAssociationTargetsAsync(
                session,
                new OctoObjectId(rtId),
                resolvedCkTypeId,
                resolvedRoleId,
                resolvedTargetTypeId,
                (GraphDirections)direction,
                null,
                queryOperation,
                paging.Skip,
                paging.Take);


            var entities = associatedResults.Items.Select(e =>
                    rtEntityToDtoMapper.ConvertToDto(resolvedTenantId, e, AttributeValueResolveFlags.ResolveEnumsToNames))
                .ToList();

            // Filter attributes if attributePaths is specified
            if (attributePaths is { Count: > 0 })
            {
                var pathSet = new HashSet<string>(attributePaths, StringComparer.OrdinalIgnoreCase);
                foreach (var entity in entities)
                {
                    FilterAttributes(entity, pathSet);
                }
            }

            return new NavigateAssociationsResponse
            {
                IsSuccess = true,
                OriginCkTypeId = ckTypeId,
                OriginRtId = rtId,
                CkRoleId = ckRoleId,
                TargetTypeId = targetTypeId,
                TotalCount = associatedResults.TotalCount,
                Entities = entities,
                Paging = paging.ToInfo(entities.Count, associatedResults.TotalCount)
            };
        }
        catch (Exception ex)
        {
            return new NavigateAssociationsResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                OriginCkTypeId = ckTypeId,
                OriginRtId = rtId,
                CkRoleId = ckRoleId,
                TargetTypeId = targetTypeId
            };
        }
    }

    /// <summary>
    ///     Traverse an association tree recursively from root entities of a given type.
    ///     Returns a hierarchical structure with children at each level.
    /// </summary>
    /// <param name="server">MCP Server instance</param>
    /// <param name="rootCkTypeId">CK Type ID of the root entities (e.g., 'Loxone/Room')</param>
    /// <param name="ckRoleId">Association role to traverse (e.g., 'System/ParentChild')</param>
    /// <param name="direction">Direction to find children: 'Inbound' means children point TO root via this role</param>
    /// <param name="maxDepth">Maximum depth to traverse (1 = direct children only, 2 = children + grandchildren, etc.)</param>
    /// <param name="attributePaths">Optional list of attribute paths to include per entity</param>
    /// <param name="rootFilters">Optional filters for root entities</param>
    /// <param name="rootTake">Page size of the root entities (default 100, maximum 1000 unless configured lower; larger is refused)</param>
    /// <param name="rootSkip">Number of root entities to skip (paging)</param>
    /// <param name="childTake">Page size of the children per node and target type (default 100, maximum 1000 unless configured lower; larger is refused)</param>
    /// <param name="maxNodes">Node budget of this call; can only lower the configured DynamicTools:MaxAssociationTreeNodes (larger is clamped)</param>
    /// <param name="tenantId">Optional tenant ID. If not specified, the tenant is resolved from the URL route.</param>
    /// <returns>Tree structure with root entities and their nested children</returns>
    [McpServerTool(Name = "get_association_tree")]
    [Description(
        "Traverse an association tree recursively. Starts from all entities of rootCkTypeId, then follows the specified association (ckRoleId) to find children at each depth level. " +
        "Example: rootCkTypeId='Loxone/Room', ckRoleId='System/ParentChild', direction='Inbound', maxDepth=2 returns all Rooms with their Categories and Controls. " +
        "Use attributePaths to reduce response size. The root entities are paged: without rootTake the default " +
        "page size is 100, the maximum is 1000 (lower if configured; see paging.maxTake) and a larger rootTake is " +
        "refused (never silently capped). The " +
        "result's paging block says whether more roots may exist (hasMore) and gives nextSkip; pass it as rootSkip " +
        "to fetch the next page of roots. The children of every node are paged too: per node and target type of the " +
        "role at most childTake children (default 100, maximum 1000 unless configured lower; a larger childTake is " +
        "refused). Every node whose children were loaded carries childPaging, one block per target type; when its " +
        "hasMore is true, fetch the remaining children of that node with navigate_associations (the hint names the " +
        "call: the node's ckTypeId and rtId, this ckRoleId and direction, the targetTypeId, skip = nextSkip and the resolved tenantId). maxDepth " +
        "is at most 5 (configurable); a larger value is refused; maxDepth 0 returns the roots only. The whole tree " +
        "is bounded by a node budget (roots and children of every depth; default 5000, configurable, maxNodes can " +
        "only lower it): once it is used up the tool reads no more children, sets truncated=true, and every node it " +
        "did not expand has childrenNotLoaded=true and a childPaging hint naming the navigate_associations call " +
        "(skip=0) that reads its children.")]
    public static async Task<AssociationTreeResponse> GetAssociationTree(
        McpServer server,
        string rootCkTypeId,
        string ckRoleId,
        CkTypeAssociationDirectionDto direction,
        [Description("Maximum depth to traverse (0 = roots only, 1 = direct children, 2 = children and grandchildren; " +
                     "default 2, maximum 5 unless configured otherwise; a larger value is refused).")]
        int maxDepth = 2,
        List<string>? attributePaths = null,
        List<SimpleFilterDto>? rootFilters = null,
        [Description("Page size for the root entities (default 100, maximum 1000 unless configured lower; a larger value is refused).")]
        int? rootTake = null,
        [Description("Number of root entities to skip (default 0). Use the nextSkip value of the previous " +
                     "result's paging block to fetch the next page of roots.")]
        int? rootSkip = null,
        [Description("Page size for the children of each node, per target type of the role (default 100, maximum " +
                     "1000 unless configured lower; a larger value is refused). Fetch further children of one node " +
                     "with navigate_associations as its childPaging hint says.")]
        int? childTake = null,
        [Description("Most nodes (roots and children of every depth) this call returns; can only lower the " +
                     "configured node budget (default 5000), a larger value is clamped to it. Must be at least 1.")]
        int? maxNodes = null,
        string? tenantId = null)
    {
        // AB#8904: the root query is paged (default 100, maximum 1000, refused above) before any engine query runs.
        var (paging, pagingError) = QueryPaging.Resolve(server, rootTake, rootSkip, "rootTake", "rootSkip");
        // AB#9101: so are the children of every node, and the depth is bounded.
        var (childPaging, childPagingError) = QueryPaging.ResolveChildren(server, childTake);
        var depthError = ValidateTreeDepth(server, maxDepth);
        // AB#9101: and the whole tree by a node budget; the caller can only lower it.
        var configuredBudget = QueryPaging.OptionsOf(server).GetEffectiveMaxAssociationTreeNodes();
        var budgetError = maxNodes is < 1 ? $"maxNodes {maxNodes} must be at least 1." : null;
        depthError ??= budgetError;
        var budget = new TreeNodeBudget(Math.Min(maxNodes ?? configuredBudget, configuredBudget));
        if (paging == null || childPaging == null || depthError != null)
        {
            return new AssociationTreeResponse
            {
                IsSuccess = false,
                ErrorMessage = pagingError ?? childPagingError ?? depthError,
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth
            };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new AssociationTreeResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        // AB#6998: accept the full id that search_types returns; unknown ids list the full candidates.
        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        await tenantRepository.LoadCacheForTenantAsync(ckCacheService);
        var rootResolution = CkTypeIdResolver.Resolve(ckCacheService, resolvedTenantId, rootCkTypeId);
        if (rootResolution.Type == null)
        {
            return new AssociationTreeResponse
            {
                IsSuccess = false,
                ErrorMessage = rootResolution.Error,
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth
            };
        }

        rootCkTypeId = CkTypeIdResolver.ToRtCkId(rootResolution.Type);

        // AB#8043: no root filter on a Hidden attribute.
        var hiddenRootUsage = AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId, rootCkTypeId,
            (rootFilters ?? []).Select(f => ((string?)f.AttributePath, "filter operator 'Equals'")));
        if (hiddenRootUsage != null)
        {
            return new AssociationTreeResponse
            {
                IsSuccess = false,
                ErrorMessage = hiddenRootUsage,
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth
            };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            var resolvedRoleId = new RtCkId<CkAssociationRoleId>(ckRoleId);
            var pathSet = attributePaths is { Count: > 0 }
                ? new HashSet<string>(attributePaths, StringComparer.OrdinalIgnoreCase)
                : null;

            // Query root entities
            var rootQuery = BuildFilter(rootFilters);
            // The roots count against the node budget too: a budget below the page size shortens the root page.
            var rootTakeInBudget = Math.Min(paging.Take, budget.Remaining);
            var rootResults = await tenantRepository.GetRtEntitiesByTypeAsync(
                session, new RtCkId<CkTypeId>(rootCkTypeId), rootQuery, paging.Skip, rootTakeInBudget);
            budget.Use(rootResults.Items.Count());
            if (rootTakeInBudget < paging.Take && paging.Skip + (long)rootTakeInBudget < rootResults.TotalCount)
            {
                budget.Truncated = true;
            }

            var rootNodes = new List<AssociationTreeNode>();
            foreach (var rootEntity in rootResults.Items)
            {
                var dto = rtEntityToDtoMapper.ConvertToDto(resolvedTenantId, rootEntity,
                    AttributeValueResolveFlags.ResolveEnumsToNames);
                if (pathSet != null)
                {
                    FilterAttributes(dto, pathSet);
                }

                var children = maxDepth > 0
                    ? await GetChildrenRecursiveAsync(session, tenantRepository, rtEntityToDtoMapper,
                        resolvedTenantId, rootEntity.RtId, rootEntity.CkTypeId!,
                        resolvedRoleId, ckRoleId, direction, maxDepth - 1, pathSet, childPaging, budget)
                    : null;

                rootNodes.Add(new AssociationTreeNode
                {
                    RtId = rootEntity.RtId.ToString(),
                    CkTypeId = rootEntity.CkTypeId?.ToString() ?? rootCkTypeId,
                    Attributes = dto.Attributes,
                    Children = children?.Children,
                    ChildPaging = children?.Paging,
                    ChildrenNotLoaded = children?.NotLoaded == true ? true : null
                });
            }

            return new AssociationTreeResponse
            {
                IsSuccess = true,
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth,
                Nodes = rootNodes,
                Paging = paging.ToInfo(rootNodes.Count, rootResults.TotalCount),
                NodeBudget = budget.Limit,
                NodeCount = budget.Used,
                Truncated = budget.Truncated,
                TruncationHint = budget.Truncated
                    ? $"The node budget of {budget.Limit} nodes was reached, the tree may be incomplete. Nodes with " +
                      "childrenNotLoaded=true were not expanded and child pages with hasMore=true were shortened: " +
                      "follow the hint in their childPaging (navigate_associations with skip = nextSkip), or call " +
                      "get_association_tree again on a subtree (rootCkTypeId and a rootFilters entry on the node's " +
                      "rtId). When the root paging block has hasMore=true, the remaining roots follow with " +
                      "rootSkip = its nextSkip."
                    : null
            };
        }
        catch (Exception ex)
        {
            return new AssociationTreeResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                CkRoleId = ckRoleId,
                Direction = direction.ToString(),
                MaxDepth = maxDepth
            };
        }
    }

    /// <summary>
    ///     AB#9101: <c>maxDepth</c> of <c>get_association_tree</c> is between 0 and
    ///     <see cref="Options.DynamicToolOptions.GetEffectiveMaxAssociationTreeDepth" /> (5 by default). Returns the error, or
    ///     null when the depth is allowed.
    /// </summary>
    private static string? ValidateTreeDepth(McpServer server, int maxDepth)
    {
        var maxAllowed = QueryPaging.OptionsOf(server).GetEffectiveMaxAssociationTreeDepth();
        if (maxDepth < 0)
        {
            return $"maxDepth {maxDepth} is negative; maxDepth must be between 0 and {maxAllowed}.";
        }

        return maxDepth > maxAllowed
            ? $"maxDepth {maxDepth} exceeds the maximum of {maxAllowed}; traverse deeper levels with a further " +
              $"get_association_tree call on the nodes of the last level (rootCkTypeId = their type)."
            : null;
    }

    /// <summary>
    ///     The children of one node, at most one page per target type of the role (AB#9101), and the paging block of
    ///     every target type that was read. Null when the role has no target type for the parent's type.
    /// </summary>
    private static async Task<(IList<AssociationTreeNode>? Children, IList<AssociationChildPaging> Paging, bool NotLoaded)?>
        GetChildrenRecursiveAsync(
        IOctoSession session,
        ITenantRepository tenantRepository,
        IRtEntityToDtoMapper rtEntityToDtoMapper,
        string tenantId,
        OctoObjectId parentRtId,
        RtCkId<CkTypeId> parentCkTypeId,
        RtCkId<CkAssociationRoleId> roleId,
        string ckRoleId,
        CkTypeAssociationDirectionDto direction,
        int remainingDepth,
        HashSet<string>? pathSet,
        QueryPaging childPaging,
        TreeNodeBudget budget)
    {
        // Find target types from the type graph's associations
        var parentTypeGraph = await tenantRepository.GetCkTypeGraphAsync(parentCkTypeId);
        var associations = direction == CkTypeAssociationDirectionDto.Inbound
            ? parentTypeGraph.Associations.In.All
            : parentTypeGraph.Associations.Out.All;

        // Get distinct target type IDs for the matching role
        // Compare using RtCkId (unversioned model + major version only)
        // The engine stores an inbound association on its target type (TargetCkTypeId = the parent's own type), so
        // the children of an inbound role are of its origin type; an outbound association points to its target type.
        var targetTypeIds = associations
            .Where(a => a.CkRoleId.ToRtCkId().Equals(roleId))
            .Select(a => direction == CkTypeAssociationDirectionDto.Inbound ? a.OriginCkTypeId : a.TargetCkTypeId)
            .Distinct()
            .ToList();

        if (targetTypeIds.Count == 0)
        {
            return null;
        }

        // Query children for each target type: one page each (AB#9101), with its own paging block.
        var children = new List<AssociationTreeNode>();
        var paging = new List<AssociationChildPaging>();
        var notLoaded = false;
        foreach (var targetTypeId in targetTypeIds)
        {
            var targetRtCkTypeId = targetTypeId.ToRtCkId();
            if (budget.Remaining <= 0)
            {
                // AB#9101: the node budget is used up - no further engine query, a hint per target type instead.
                budget.Truncated = true;
                notLoaded = true;
                paging.Add(new AssociationChildPaging
                {
                    TargetCkTypeId = targetRtCkTypeId.ToString(),
                    Paging = childPaging.ToNotLoadedChildInfo(parentCkTypeId.ToString(), parentRtId.ToString(),
                        ckRoleId, direction.ToString(), targetRtCkTypeId.ToString(), tenantId)
                });
                continue;
            }

            var takeInBudget = Math.Min(childPaging.Take, budget.Remaining);
            var childResults = await tenantRepository.GetRtAssociationTargetsAsync(
                session, parentRtId, parentCkTypeId, roleId,
                targetRtCkTypeId,
                (GraphDirections)direction, null, RtEntityQueryOptions.Create(), childPaging.Skip, takeInBudget);
            var page = childResults.Items.ToList();
            budget.Use(page.Count);
            if (takeInBudget < childPaging.Take && childPaging.Skip + (long)page.Count < childResults.TotalCount)
            {
                budget.Truncated = true;
            }

            var returned = 0;
            foreach (var childEntity in page)
            {
                returned++;
                var dto = rtEntityToDtoMapper.ConvertToDto(tenantId, childEntity,
                    AttributeValueResolveFlags.ResolveEnumsToNames);
                if (pathSet != null)
                {
                    FilterAttributes(dto, pathSet);
                }

                var grandChildren = remainingDepth > 0
                    ? await GetChildrenRecursiveAsync(session, tenantRepository, rtEntityToDtoMapper,
                        tenantId, childEntity.RtId, childEntity.CkTypeId!,
                        roleId, ckRoleId, direction, remainingDepth - 1, pathSet, childPaging, budget)
                    : null;

                children.Add(new AssociationTreeNode
                {
                    RtId = childEntity.RtId.ToString(),
                    CkTypeId = childEntity.CkTypeId?.ToString() ?? "",
                    Attributes = dto.Attributes,
                    Children = grandChildren?.Children,
                    ChildPaging = grandChildren?.Paging,
                    ChildrenNotLoaded = grandChildren?.NotLoaded == true ? true : null
                });
            }

            paging.Add(new AssociationChildPaging
            {
                TargetCkTypeId = targetRtCkTypeId.ToString(),
                Paging = childPaging.ToChildInfo(returned, childResults.TotalCount, parentCkTypeId.ToString(),
                    parentRtId.ToString(), ckRoleId, direction.ToString(), targetRtCkTypeId.ToString(), tenantId)
            });
        }

        return (children.Count > 0 ? children : null, paging, notLoaded);
    }

    /// <summary>
    ///     The node budget of one <c>get_association_tree</c> call (AB#9101): roots and children of every depth count.
    /// </summary>
    private sealed class TreeNodeBudget(int limit)
    {
        public int Limit { get; } = limit;
        public int Used { get; private set; }
        public int Remaining => Limit - Used;

        /// <summary>True when a page was shortened or children were not read because of the budget.</summary>
        public bool Truncated { get; set; }

        public void Use(int count) => Used += count;
    }

    #region Helper Methods

    /// <summary>
    ///     Filters entity DTO attributes to only include those matching the specified paths.
    ///     Supports dot notation for record attributes (e.g., "States.Name" keeps the Name
    ///     attribute within each States record).
    /// </summary>
    internal static void FilterAttributes(RtTypeWithAttributesDto entityDto, HashSet<string> pathSet)
    {
        if (entityDto.Attributes == null)
        {
            return;
        }

        // Build lookup: top-level attribute name → set of sub-paths (for records)
        var topLevelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recordSubPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in pathSet)
        {
            var dotIndex = path.IndexOf('.');
            if (dotIndex > 0)
            {
                var topLevel = path[..dotIndex];
                var subPath = path[(dotIndex + 1)..];
                topLevelPaths.Add(topLevel);
                if (!recordSubPaths.TryGetValue(topLevel, out var subPaths))
                {
                    subPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    recordSubPaths[topLevel] = subPaths;
                }

                subPaths.Add(subPath);
            }
            else
            {
                topLevelPaths.Add(path);
            }
        }

        // Filter: keep only matching attributes
        var filtered = new List<RtEntityAttributeDto>();
        foreach (var attr in entityDto.Attributes)
        {
            if (!topLevelPaths.Contains(attr.AttributeName))
            {
                continue;
            }

            // If there are sub-paths for this attribute, filter record attributes
            if (recordSubPaths.TryGetValue(attr.AttributeName, out var subPathSet) && attr.Value != null)
            {
                FilterRecordAttributes(attr, subPathSet);
            }

            filtered.Add(attr);
        }

        entityDto.Attributes = filtered;
    }

    private static void FilterRecordAttributes(RtEntityAttributeDto attr, HashSet<string> subPathSet)
    {
        if (attr.Value is RtRecordDto record)
        {
            FilterAttributes(record, subPathSet);
        }
        else if (attr.Value is IEnumerable<object> records)
        {
            foreach (var item in records)
            {
                if (item is RtRecordDto recordItem)
                {
                    FilterAttributes(recordItem, subPathSet);
                }
            }
        }
    }

    /// <summary>
    ///     Resolves a short association role ID (e.g., "System/ParentChild") to the full versioned ID
    ///     (e.g., "System-2.0.9/ParentChild-1") by matching against the type graph's associations.
    /// </summary>
    private static string? ResolveAssociationRoleId(CkTypeGraph typeGraph, string ckRoleId,
        CkTypeAssociationDirectionDto direction)
    {
        var associations = direction == CkTypeAssociationDirectionDto.Inbound
            ? typeGraph.Associations.In.All
            : typeGraph.Associations.Out.All;

        // Try exact match first
        var match = associations.FirstOrDefault(a => a.CkRoleId.ToString() == ckRoleId);
        if (match != null)
        {
            return match.CkRoleId.ToString();
        }

        // Try short-name match: "System/ParentChild" matches "System-2.0.9/ParentChild-1"
        var parts = ckRoleId.Split('/');
        if (parts.Length == 2)
        {
            var modelPrefix = parts[0]; // e.g., "System"
            var roleName = parts[1]; // e.g., "ParentChild"

            match = associations.FirstOrDefault(a =>
            {
                var roleStr = a.CkRoleId.ToString();
                var aParts = roleStr.Split('/');
                if (aParts.Length != 2)
                {
                    return false;
                }

                return aParts[0].StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase) &&
                       aParts[1].StartsWith(roleName, StringComparison.OrdinalIgnoreCase);
            });
        }

        return match?.CkRoleId.ToString();
    }

    /// <summary>
    ///     Matches a versioned CK role ID against a potentially short role ID.
    ///     E.g., "System-2.0.9/ParentChild-1" matches "System/ParentChild".
    /// </summary>
    private static bool MatchesRoleId(string fullRoleId, string shortOrFullRoleId)
    {
        if (fullRoleId == shortOrFullRoleId)
        {
            return true;
        }

        var fullParts = fullRoleId.Split('/');
        var shortParts = shortOrFullRoleId.Split('/');
        if (fullParts.Length != 2 || shortParts.Length != 2)
        {
            return false;
        }

        // "System-2.0.9" starts with "System", "ParentChild-1" starts with "ParentChild"
        return fullParts[0].StartsWith(shortParts[0], StringComparison.OrdinalIgnoreCase) &&
               fullParts[1].StartsWith(shortParts[1], StringComparison.OrdinalIgnoreCase);
    }

    private static RtEntityQueryOptions BuildFilter(List<SimpleFilterDto>? simpleFilters)
    {
        // Build query operation
        var queryOperation = RtEntityQueryOptions.Create();

        // Parse simple filters if provided
        if (simpleFilters is { Count: > 0 })
        {
            foreach (var simpleFilterDto in simpleFilters)
            {
                queryOperation.FieldEquals(simpleFilterDto.AttributePath, simpleFilterDto.Value);
            }
        }

        return queryOperation;
    }


    /// <summary>
    ///     Baut typisierte Filter in DataQueryOperation ein
    /// </summary>
    private static void BuildTypedFilters(FieldFilterCriteriaDto filterCriteriaDto,
        FieldFilterCriteria fieldFilterCriteria)
    {
        ApplyFieldFilters(filterCriteriaDto, fieldFilterCriteria);

        // Handle nested filters with logical operators
        if (filterCriteriaDto.NestedFilters?.Any() == true)
        {
            foreach (var nestedFilterDto in filterCriteriaDto.NestedFilters)
            {
                var nestedFilter = FieldFilterCriteria.Create((LogicalOperators)nestedFilterDto.Operator);
                BuildTypedFilters(nestedFilterDto, nestedFilter);
                fieldFilterCriteria.AddNestedFilter(nestedFilter);
            }
        }
    }

    private static void ApplyFieldFilters(FieldFilterCriteriaDto filterCriteriaDto,
        FieldFilterCriteria fieldFilterCriteria)
    {
        foreach (var fieldFilter in filterCriteriaDto.Fields)
        {
            ApplyFieldFilter(fieldFilter, fieldFilterCriteria);
        }
    }

    /// <summary>
    ///     Wendet einen einzelnen Feld-Filter an
    /// </summary>
    private static void ApplyFieldFilter(FieldFilterDto filter, FieldFilterCriteria fieldFilterCriteria)
    {
        switch (filter.Operator)
        {
            case FilterOperatorDto.Equals:
                fieldFilterCriteria.FieldEquals(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.NotEquals:
                fieldFilterCriteria.FieldNotEquals(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.Contains:
                fieldFilterCriteria.FieldContains(filter.AttributePath, filter.Value?.ToString());
                break;
            case FilterOperatorDto.StartsWith:
                fieldFilterCriteria.FieldStartsWith(filter.AttributePath, filter.Value?.ToString());
                break;
            case FilterOperatorDto.EndsWith:
                fieldFilterCriteria.FieldEndsWith(filter.AttributePath, filter.Value?.ToString());
                break;
            case FilterOperatorDto.GreaterThan:
                fieldFilterCriteria.FieldGreaterThan(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.GreaterThanOrEqual:
                fieldFilterCriteria.FieldGreaterThanOrEqual(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.LessThan:
                fieldFilterCriteria.FieldLessThan(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.LessThanOrEqual:
                fieldFilterCriteria.FieldLessThanOrEqual(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.Between:
                fieldFilterCriteria.FieldBetween(filter.AttributePath, filter.Value, filter.SecondValue);
                break;
            case FilterOperatorDto.In:
                if (filter.Value is IEnumerable<object> values)
                {
                    fieldFilterCriteria.FieldIn(filter.AttributePath, values);
                }

                break;
            case FilterOperatorDto.NotIn:
                if (filter.Value is IEnumerable<object> notInValues)
                {
                    fieldFilterCriteria.FieldNotIn(filter.AttributePath, notInValues);
                }

                break;
            case FilterOperatorDto.IsNull:
                fieldFilterCriteria.FieldIsNull(filter.AttributePath);
                break;
            case FilterOperatorDto.IsNotNull:
                fieldFilterCriteria.FieldIsNotNull(filter.AttributePath);
                break;
            case FilterOperatorDto.Regex:
                fieldFilterCriteria.FieldRegex(filter.AttributePath, filter.Value?.ToString());
                break;
            case FilterOperatorDto.Like:
                fieldFilterCriteria.FieldLike(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.AnyEq:
                fieldFilterCriteria.FieldAnyEq(filter.AttributePath, filter.Value);
                break;
            case FilterOperatorDto.AnyLike:
                fieldFilterCriteria.FieldAnyLike(filter.AttributePath, filter.Value);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(filter.Operator), filter.Operator,
                    $@"Filter operator {filter.Operator} unsupported");
        }
    }

    /// <summary>
    ///     Lists the filter usages that are not allowed on a Secret attribute (every operator except
    ///     IsNull / IsNotNull), recursively through nested filter groups. Used for the Secret pre-validation of
    ///     the query and aggregation tools (AB#5543).
    /// </summary>
    internal static IEnumerable<(string? Path, string Operation)> SecretRelevantFilterUsages(
        FieldFilterCriteriaDto? filters)
    {
        if (filters == null)
        {
            yield break;
        }

        foreach (var field in filters.Fields)
        {
            if (field.Operator is not (FilterOperatorDto.IsNull or FilterOperatorDto.IsNotNull))
            {
                yield return (field.AttributePath, $"filter operator '{field.Operator}'");
            }
        }

        foreach (var nested in filters.NestedFilters ?? [])
        {
            foreach (var usage in SecretRelevantFilterUsages(nested))
            {
                yield return usage;
            }
        }
    }

    /// <summary>
    ///     Every filter usage (all operators, IsNull / IsNotNull included), recursively through nested filter groups.
    ///     Used for the Hidden pre-validation of the query and aggregation tools (AB#8043): unlike a Secret attribute, a
    ///     Hidden one supports no operator at all, because even IsNull tells whether a value is set.
    /// </summary>
    internal static IEnumerable<(string? Path, string Operation)> AllFilterUsages(FieldFilterCriteriaDto? filters)
    {
        if (filters == null)
        {
            yield break;
        }

        foreach (var field in filters.Fields)
        {
            yield return (field.AttributePath, $"filter operator '{field.Operator}'");
        }

        foreach (var nested in filters.NestedFilters ?? [])
        {
            foreach (var usage in AllFilterUsages(nested))
            {
                yield return usage;
            }
        }
    }

    /// <summary>
    ///     How a write tool treats values that target Secret attributes (AB#5543).
    /// </summary>
    internal enum SecretWritePolicy
    {
        /// <summary>
        ///     Medium-risk generic writes: non-empty secret values are refused (route to set_entity_secrets),
        ///     "unchanged" inputs for secrets are dropped, other attributes pass through.
        /// </summary>
        RefuseSecretValues,

        /// <summary>
        ///     High-risk <c>set_entity_secrets</c> / <c>secrets</c> of <c>create_entity_with_secrets</c>: only Secret
        ///     attributes with a non-empty string value are accepted (placeholder-looking strings are ordinary values).
        /// </summary>
        SecretValuesOnly
    }

    /// <summary>A <c>ckTypeId</c> resolved against the tenant CK cache (AB#7553), in both spellings the engine needs.</summary>
    /// <param name="Error">Error naming the id the caller passed, or <c>null</c> when it resolved.</param>
    /// <param name="RtCkId">Runtime id <c>Model/Type-n</c> (model without version) for the RtCkId/RtEntityId engine calls.</param>
    /// <param name="FullId">Full id <c>Model-x.y.z/Type-n</c> for the CkId engine calls.</param>
    internal sealed record ResolvedCkType(string? Error, string RtCkId, string FullId);

    private static UpdateEntityResponse KnowledgeUpdateRefusal(
        (string Message, IReadOnlyDictionary<string, string> Parameters) refusal, string ckTypeId, string rtId,
        string code = KnowledgeWriteRefusal.Code) => new()
    {
        IsSuccess = false,
        ErrorMessage = refusal.Message,
        ErrorCode = code,
        ErrorParameters = refusal.Parameters,
        TypeId = ckTypeId,
        RtId = rtId
    };

    private static DeleteEntityResponse KnowledgeDeleteRefusal(
        (string Message, IReadOnlyDictionary<string, string> Parameters) refusal, string ckTypeId, string rtId,
        string code = KnowledgeWriteRefusal.Code) => new()
    {
        IsSuccess = false,
        ErrorMessage = refusal.Message,
        ErrorCode = code,
        ErrorParameters = refusal.Parameters,
        CkTypeId = ckTypeId,
        RtId = rtId
    };

    /// <summary>
    ///     navigate_associations reads its source with the caller's spelling of the type; resolve it like the other tools
    ///     (a full id carries the model version the CK cache keys leave out) before the stored type is compared.
    /// </summary>
    private static async Task<bool> IsSourceStoredAsAsync(McpServer server, ITenantRepository tenantRepository,
        RtEntity sourceEntity, string ckTypeId)
    {
        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
        var type = await ResolveCkTypeAsync(ckCacheService, tenantRepository, ckTypeId);
        return type.Error == null && StoredTypeCheck.IsStoredAs(sourceEntity, ckCacheService,
            tenantRepository.TenantId, new RtCkId<CkTypeId>(type.RtCkId));
    }

    /// <summary>
    ///     Resolves the <c>ckTypeId</c> the caller passed (full id from get_type_schema, runtime id, or a unique short
    ///     spelling) through <see cref="CkTypeIdResolver" />. An unknown or ambiguous id yields an error that names it.
    /// </summary>
    internal static async Task<ResolvedCkType> ResolveCkTypeAsync(ICkCacheService ckCacheService,
        ITenantRepository tenantRepository, string ckTypeId)
    {
        await tenantRepository.LoadCacheForTenantAsync(ckCacheService);
        var resolution = CkTypeIdResolver.Resolve(ckCacheService, tenantRepository.TenantId, ckTypeId);
        return resolution.Type == null
            ? new ResolvedCkType(resolution.Error ?? $"CkTypeId '{ckTypeId}' could not be resolved.", ckTypeId, ckTypeId)
            : new ResolvedCkType(null, CkTypeIdResolver.ToRtCkId(resolution.Type),
                CkTypeIdResolver.Full(resolution.Type));
    }

    /// <summary>
    ///     Classifies each attribute write against the CK type graph and applies the
    ///     <paramref name="policy" />. Returns an error message (never containing a value) or <c>null</c> with
    ///     the writes that should actually be assigned.
    /// </summary>
    internal static string? PrepareSecretAwareWrites(ICkCacheService ckCacheService, string tenantId,
        string ckTypeId, List<AttributeUpdateItem> entityData, SecretWritePolicy policy,
        out List<AttributeUpdateItem> effectiveData)
    {
        effectiveData = new List<AttributeUpdateItem>(entityData.Count);
        foreach (var item in entityData)
        {
            var isSecret = SecretAttributePaths.IsSecretPath(ckCacheService, tenantId, ckTypeId, item.AttributePath);
            if (!isSecret)
            {
                if (policy == SecretWritePolicy.SecretValuesOnly)
                {
                    return $"Attribute '{item.AttributePath}' is not a Secret attribute of '{ckTypeId}'. " +
                           "'secrets' only accepts Secret attributes; pass other attributes via update_entity " +
                           "(existing entity) or entityData (create_entity_with_secrets).";
                }

                effectiveData.Add(item);
                continue;
            }

            var kind = ClassifySecretInput(item.Value, out var text);
            switch (kind)
            {
                case SecretInputKind.Unchanged when policy == SecretWritePolicy.RefuseSecretValues:
                    // null / "" / echoed {isSet} marker: the stored secret stays as it is (concept §4.3).
                    continue;
                case SecretInputKind.Unchanged:
                    return $"Secret attribute '{item.AttributePath}' needs a non-empty string value. " +
                           "Use clearSecretAttributes to clear a secret.";
                case SecretInputKind.Invalid:
                    return $"Secret attribute '{item.AttributePath}' only accepts a string value.";
            }

            if (policy == SecretWritePolicy.RefuseSecretValues)
            {
                return $"Attribute '{item.AttributePath}' is a Secret attribute. Setting a secret is a high-risk " +
                       "operation and is not done by this tool: call set_entity_secrets for an existing entity, or " +
                       "create_entity_with_secrets to create an entity together with its secrets.";
            }

            effectiveData.Add(new AttributeUpdateItem { AttributePath = item.AttributePath, Value = text });
        }

        return null;
    }

    private enum SecretInputKind
    {
        Unchanged,
        Value,
        Invalid
    }

    private static SecretInputKind ClassifySecretInput(object? value, out string? text)
    {
        text = null;
        switch (value)
        {
            case null:
                return SecretInputKind.Unchanged;
            case string s:
                text = s;
                return s.Length == 0 ? SecretInputKind.Unchanged : SecretInputKind.Value;
            case JsonElement json:
                switch (json.ValueKind)
                {
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                    case JsonValueKind.Object: // echoed read marker { "isSet": ... }
                        return SecretInputKind.Unchanged;
                    case JsonValueKind.String:
                        text = json.GetString();
                        return string.IsNullOrEmpty(text) ? SecretInputKind.Unchanged : SecretInputKind.Value;
                    default:
                        return SecretInputKind.Invalid;
                }
            case IDictionary<string, object?>:
            case OctoSecretStateDto:
                return SecretInputKind.Unchanged;
            default:
                return SecretInputKind.Invalid;
        }
    }

    private static void Assign(RtEntity rtEntity, ICkCacheService ckCacheService, string tenantId,
        List<AttributeUpdateItem> entityData)
    {
        foreach (var attributeUpdateItem in entityData)
        {
            object? value = null;

            switch (attributeUpdateItem.Value)
            {
                case string stringValue:
                    value = stringValue;
                    break;
                case JsonElement jsonElement:
                    if (jsonElement.ValueKind == JsonValueKind.String)
                    {
                        value = jsonElement.GetString();
                    }
                    else if (jsonElement.ValueKind == JsonValueKind.Number)
                    {
                        if (jsonElement.TryGetInt32(out var intValue))
                        {
                            value = intValue;
                        }
                        else if (jsonElement.TryGetInt64(out var longValue))
                        {
                            value = longValue;
                        }
                        else if (jsonElement.TryGetDouble(out var doubleValue))
                        {
                            value = doubleValue;
                        }
                    }
                    else if (jsonElement.ValueKind == JsonValueKind.True)
                    {
                        value = true;
                    }
                    else if (jsonElement.ValueKind == JsonValueKind.False)
                    {
                        value = false;
                    }
                    else if (jsonElement.ValueKind == JsonValueKind.Null)
                    {
                        value = null;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"Unsupported JSON value type for attribute '{attributeUpdateItem.AttributePath}'");
                    }

                    break;
            }

            rtEntity.SetAttributeValueByAccessPath(ckCacheService, tenantId, attributeUpdateItem.AttributePath, value);
        }
    }

    #endregion
}