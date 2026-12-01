namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     The exact formats of a runtime model and a pipeline definition, each with one complete example, as constants so
///     the tool descriptions of <c>import_runtime_model</c> and <c>deploy_pipeline</c> carry them (an agent reads the
///     description, not a knowledge page). The builder agent's instructions (System.Ai.Builder) carry the same
///     examples; <c>ToolFormatExamplesTests</c> checks that the runtime model reads with the importer's serializer and
///     the pipeline definition parses.
/// </summary>
internal static class ToolFormatExamples
{
    /// <summary>A pipeline definition: an authenticated HTTP route that stores one reading entity per call.</summary>
    public const string PipelineDefinition =
        "triggers:\n" +
        "  - type: FromHttpRequest@2\n" +
        "    method: Post\n" +
        "    path: /readings\n" +
        "transformations:\n" +
        "  - type: CreateUpdateInfo@1\n" +
        "    updateKind: Insert\n" +
        "    ckTypeId: Greenhouse/TemperatureReading\n" +
        "    rtIdPath: $.newReadingRtId\n" +
        "    generateRtId: true\n" +
        "    targetPath: $.updates\n" +
        "    targetValueWriteMode: Append\n" +
        "    targetValueKind: Array\n" +
        "    attributeUpdates:\n" +
        "      - attributeName: room\n" +
        "        attributeValueType: String\n" +
        "        valuePath: $.body.room\n" +
        "      - attributeName: temperature\n" +
        "        attributeValueType: Double\n" +
        "        valuePath: $.body.temperature\n" +
        "  - type: ApplyChanges@2\n" +
        "    entityUpdatesPath: $.updates\n" +
        "  - type: SetPrimitiveValue@1\n" +
        "    valuePath: $.updates[0].RtId\n" +
        "    valueType: String\n" +
        "    targetPath: $.readingId\n" +
        "  - type: Project@1\n" +
        "    clear: true\n" +
        "    fields:\n" +
        "      - path: $.readingId\n" +
        "        inclusion: true\n";

    /// <summary>The rules of a pipeline definition, in front of the example.</summary>
    public const string PipelineRules =
        "Pipeline definition format: YAML with triggers and transformations; every node has a type with its version " +
        "(Name@N) and only the properties that node's schema lists (get_pipeline_schema; the schema does not refuse an " +
        "unknown property such as insertMode, but the deployment can fail on it). ckTypeId is the CK type without versions (Model/Type), attributeName the attribute's " +
        "name in camelCase (get_type_schema). Validate with validate_pipeline_definition first; a definition that " +
        "fails the adapter's pipeline schema is refused before it becomes a proposal. Complete example (POST /readings " +
        "stores one reading and answers its id):\n";

    /// <summary>
    ///     A runtime model that creates a data flow with one pipeline on the Mesh Adapter: the format
    ///     <c>import_runtime_model</c> reads.
    /// </summary>
    public const string RuntimeModel =
        "$schema: https://schemas.meshmakers.cloud/runtime-model.schema.json\n" +
        "dependencies:\n" +
        "  - System.Communication-[4.5,5.0)\n" +
        "entities:\n" +
        "  - rtId: '6a1f00000000000000000001'\n" +
        "    ckTypeId: System.Communication/DataFlow\n" +
        "    attributes:\n" +
        "      - id: System/Name\n" +
        "        value: Greenhouse readings\n" +
        "  - rtId: '6a1f00000000000000000002'\n" +
        "    ckTypeId: System.Communication/Pipeline\n" +
        "    attributes:\n" +
        "      - id: System/Name\n" +
        "        value: Store reading\n" +
        "      - id: System.Communication/PipelineDefinition\n" +
        "        value: |\n" +
        "          triggers:\n" +
        "            - type: FromHttpRequest@2\n" +
        "              method: Post\n" +
        "              path: /readings\n" +
        "          transformations:\n" +
        "            - type: CreateUpdateInfo@1\n" +
        "              updateKind: Insert\n" +
        "              ckTypeId: Greenhouse/TemperatureReading\n" +
        "              rtIdPath: $.newReadingRtId\n" +
        "              generateRtId: true\n" +
        "              targetPath: $.updates\n" +
        "              targetValueWriteMode: Append\n" +
        "              targetValueKind: Array\n" +
        "              attributeUpdates:\n" +
        "                - attributeName: room\n" +
        "                  attributeValueType: String\n" +
        "                  valuePath: $.body.room\n" +
        "                - attributeName: temperature\n" +
        "                  attributeValueType: Double\n" +
        "                  valuePath: $.body.temperature\n" +
        "            - type: ApplyChanges@2\n" +
        "              entityUpdatesPath: $.updates\n" +
        "            - type: SetPrimitiveValue@1\n" +
        "              valuePath: $.updates[0].RtId\n" +
        "              valueType: String\n" +
        "              targetPath: $.readingId\n" +
        "            - type: Project@1\n" +
        "              clear: true\n" +
        "              fields:\n" +
        "                - path: $.readingId\n" +
        "                  inclusion: true\n" +
        "    associations:\n" +
        "      - roleId: System/ParentChild\n" +
        "        targetRtId: '6a1f00000000000000000001'\n" +
        "        targetCkTypeId: System.Communication/DataFlow\n" +
        "      - roleId: System.Communication/Executes\n" +
        "        targetRtId: '670000000000000000000002'\n" +
        "        targetCkTypeId: System.Communication/Adapter\n";

    /// <summary>The rules of a runtime model, in front of the example.</summary>
    public const string RuntimeModelRules =
        "Runtime model format: YAML with $schema, dependencies (CK models with a version range) and entities. Each " +
        "entity has rtId (24 hex characters, in quotes, new for an entity the file creates), ckTypeId (Model/Type), " +
        "attributes as a LIST of {id, value} where id is the CK attribute id (Model/AttributeName, e.g. System/Name, " +
        "System.Communication/PipelineDefinition - never a map, never a camelCase name), and associations as a list " +
        "of {roleId, targetRtId, targetCkTypeId}. Each pipeline links its data flow (System/ParentChild) and its " +
        "adapter (System.Communication/Executes; the Mesh Adapter of a starter tenant is 670000000000000000000002). A " +
        "pipeline's full definition goes into PipelineDefinition as a block (|). Complete example (a data flow with one " +
        "pipeline on the Mesh Adapter):\n";
}
