using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ProgrammePulse.Models.ProgrammeAgent;

namespace ProgrammePulse.Services.ProgrammeAgent;

public sealed record McpHandleOutcome(bool IsNotification, string? ResponseJson);

public interface IProgrammeAgentMcpHandler
{
    Task<McpHandleOutcome> HandleAsync(string rawRequestBody, AuthenticatedMcpToken token, CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure JSON-RPC 2.0 Streamable HTTP Model Context Protocol (MCP) handler for
/// AssayerHQ's read-only "Master Programme Agent" surface.
///
/// Supports: initialize, notifications/initialized, ping, tools/list,
/// tools/call, prompts/list, prompts/get. Strictly read-only — no write or
/// mutation tools exist.
/// </summary>
public sealed class ProgrammeAgentMcpHandler(IProgrammeAgentQueryService queryService) : IProgrammeAgentMcpHandler
{
    public const string ProtocolVersion = "2025-03-26";
    public const string ServerName = "assayerhq-programme-agent";
    public const string ServerVersion = "0.1.0";

    public const string ToolProgrammeOverview = "get_programme_overview";
    public const string ToolProjectDetail = "get_project_detail";
    public const string ToolAgentSpendAndUsage = "get_agent_spend_and_usage";
    public const string ToolProgrammeEvidenceGaps = "get_programme_evidence_gaps";
    public const string PromptProgrammeRoiReview = "programme_roi_review";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    public async Task<McpHandleOutcome> HandleAsync(
        string rawRequestBody,
        AuthenticatedMcpToken token,
        CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            if (string.IsNullOrWhiteSpace(rawRequestBody))
            {
                return JsonRpcError(null, -32700, "Parse error: request body was empty.");
            }
            doc = JsonDocument.Parse(rawRequestBody);
        }
        catch (JsonException)
        {
            return JsonRpcError(null, -32700, "Parse error: request body is not valid JSON.");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return JsonRpcError(null, -32600, "Invalid Request: expected a JSON-RPC 2.0 object.");
            }

            var root = doc.RootElement;
            var hasId = root.TryGetProperty("id", out var idElement)
                        && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null;
            JsonNode? idNode = hasId ? JsonNode.Parse(idElement.GetRawText()) : null;

            if (!root.TryGetProperty("jsonrpc", out var versionEl)
                || versionEl.ValueKind != JsonValueKind.String
                || !string.Equals(versionEl.GetString(), "2.0", StringComparison.Ordinal))
            {
                return JsonRpcError(idNode, -32600, "Invalid Request: jsonrpc must be \"2.0\".");
            }

            if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
            {
                return JsonRpcError(idNode, -32600, "Invalid Request: method is required.");
            }

            var method = methodEl.GetString()!;
            root.TryGetProperty("params", out var paramsEl);

            // Notifications carry no id and expect HTTP 202 Accepted with no JSON-RPC response body.
            if (method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return new McpHandleOutcome(true, null);
            }

            return method switch
            {
                "initialize" => JsonRpcResult(idNode, BuildInitializeResult()),
                "ping" => JsonRpcResult(idNode, new JsonObject()),
                "tools/list" => JsonRpcResult(idNode, BuildToolsList()),
                "tools/call" => await HandleToolCallAsync(idNode, paramsEl, token, cancellationToken),
                "prompts/list" => JsonRpcResult(idNode, BuildPromptsList()),
                "prompts/get" => HandlePromptGet(idNode, paramsEl),
                _ => JsonRpcError(idNode, -32601, $"Method not found: '{method}'.")
            };
        }
    }

    private static object BuildInitializeResult() => new
    {
        protocolVersion = ProtocolVersion,
        capabilities = new
        {
            tools = new { listChanged = false },
            prompts = new { listChanged = false }
        },
        serverInfo = new
        {
            name = ServerName,
            version = ServerVersion
        },
        instructions =
            "Read-only AssayerHQ Programme Agent MCP server. Query combined programme delivery, Evidence Check findings, financials (when token scope permits) and AI agent activity. Always cite exact record IDs and figures from tool outputs. Never fabricate costs, budgets, links or ROI — where a field is null or listed in dataGaps/missingForRoi, state plainly that the data is missing."
    };

    private static object BuildToolsList() => new
    {
        tools = new object[]
        {
            new
            {
                name = ToolProgrammeOverview,
                description = "Combined portfolio and programme snapshot for this organisation: delivery progress, health signals, Evidence Check readiness and top findings, open risks/issues/alerts, AI agent activity totals, programme budgets/spend (when token permits commercials) and explicit data gaps.",
                inputSchema = new
                {
                    type = "object",
                    properties = new { },
                    additionalProperties = false
                },
                annotations = ReadOnlyAnnotations()
            },
            new
            {
                name = ToolProjectDetail,
                description = "Detailed view of a single project by ProjectKey (GUID), external ID, or name: workstream progress, milestones, open risks and issues, Evidence Check findings, explicitly linked AI agent runs and models, financials (when token permits commercials), and explicit ROI readiness / missingForRoi list.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        project = new
                        {
                            type = "string",
                            description = "ProjectKey (GUID), external ID, or project name."
                        }
                    },
                    required = new[] { "project" },
                    additionalProperties = false
                },
                annotations = ReadOnlyAnnotations()
            },
            new
            {
                name = ToolAgentSpendAndUsage,
                description = "Breakdown of AI agent activity by tool/vendor, model (including Amazon Ergo), and workspace, including input/output/cached tokens, monetary spend (when token permits commercials), unlinked-run share, and review/merge governance findings.",
                inputSchema = new
                {
                    type = "object",
                    properties = new { },
                    additionalProperties = false
                },
                annotations = ReadOnlyAnnotations()
            },
            new
            {
                name = ToolProgrammeEvidenceGaps,
                description = "Consolidated list of evidence gaps across delivery Evidence Check, AI agent activity (unlinked runs, unreviewed merges, missing models/costs), budgets/unpriced hours, sync freshness, and missing ROI outcome baselines.",
                inputSchema = new
                {
                    type = "object",
                    properties = new { },
                    additionalProperties = false
                },
                annotations = ReadOnlyAnnotations()
            }
        }
    };

    private static object ReadOnlyAnnotations() => new
    {
        readOnlyHint = true,
        destructiveHint = false,
        idempotentHint = true,
        openWorldHint = false
    };

    private async Task<McpHandleOutcome> HandleToolCallAsync(
        JsonNode? idNode,
        JsonElement paramsEl,
        AuthenticatedMcpToken token,
        CancellationToken cancellationToken)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object
            || !paramsEl.TryGetProperty("name", out var nameEl)
            || nameEl.ValueKind != JsonValueKind.String)
        {
            return JsonRpcError(idNode, -32602, "Invalid params: tools/call requires a string 'name'.");
        }

        var toolName = nameEl.GetString()!;
        paramsEl.TryGetProperty("arguments", out var argsEl);

        object payload;
        switch (toolName)
        {
            case ToolProgrammeOverview:
                payload = await queryService.GetProgrammeOverviewAsync(token.TenantId, token.IncludeCommercials, cancellationToken);
                break;

            case ToolProjectDetail:
            {
                string? projectQuery = null;
                if (argsEl.ValueKind == JsonValueKind.Object && argsEl.TryGetProperty("project", out var projEl) && projEl.ValueKind == JsonValueKind.String)
                {
                    projectQuery = projEl.GetString();
                }

                if (string.IsNullOrWhiteSpace(projectQuery))
                {
                    return JsonRpcError(idNode, -32602, "Invalid params: get_project_detail requires a non-empty string 'project' argument.");
                }

                payload = await queryService.GetProjectDetailAsync(token.TenantId, projectQuery, token.IncludeCommercials, cancellationToken);
                break;
            }

            case ToolAgentSpendAndUsage:
                payload = await queryService.GetAgentSpendAndUsageAsync(token.TenantId, token.IncludeCommercials, cancellationToken);
                break;

            case ToolProgrammeEvidenceGaps:
                payload = await queryService.GetProgrammeEvidenceGapsAsync(token.TenantId, token.IncludeCommercials, cancellationToken);
                break;

            default:
                return JsonRpcError(idNode, -32602, $"Unknown tool: '{toolName}'.");
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        return JsonRpcResult(idNode, new
        {
            content = new object[]
            {
                new { type = "text", text = payloadJson }
            },
            structuredContent = payload,
            isError = false
        });
    }

    private static object BuildPromptsList() => new
    {
        prompts = new object[]
        {
            new
            {
                name = PromptProgrammeRoiReview,
                description = "Guide the LLM as a Master Programme Agent to inspect combined delivery, cost and AI agent data in AssayerHQ and produce evidence-backed recommendations on progress, cost and ROI.",
                arguments = new object[]
                {
                    new
                    {
                        name = "focus",
                        description = "Optional programme name, project name, or executive question to focus the review on.",
                        required = false
                    }
                }
            }
        }
    };

    private static McpHandleOutcome HandlePromptGet(JsonNode? idNode, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object
            || !paramsEl.TryGetProperty("name", out var nameEl)
            || nameEl.ValueKind != JsonValueKind.String)
        {
            return JsonRpcError(idNode, -32602, "Invalid params: prompts/get requires a string 'name'.");
        }

        var promptName = nameEl.GetString()!;
        if (!string.Equals(promptName, PromptProgrammeRoiReview, StringComparison.Ordinal))
        {
            return JsonRpcError(idNode, -32602, $"Unknown prompt: '{promptName}'.");
        }

        string? focus = null;
        if (paramsEl.TryGetProperty("arguments", out var argsEl)
            && argsEl.ValueKind == JsonValueKind.Object
            && argsEl.TryGetProperty("focus", out var focusEl)
            && focusEl.ValueKind == JsonValueKind.String)
        {
            focus = focusEl.GetString()?.Trim();
        }

        var focusLine = string.IsNullOrWhiteSpace(focus)
            ? "Review the full portfolio for this organisation."
            : $"Focus the review on: {focus}";

        var promptText =
            "You are acting as a Master Programme Agent reviewing verified data from AssayerHQ.\n\n" +
            $"{focusLine}\n\n" +
            "Follow these steps:\n" +
            "1. Call get_programme_overview and get_programme_evidence_gaps first to establish the baseline and see which figures are decision-ready.\n" +
            "2. Call get_agent_spend_and_usage to inspect AI agent activity by vendor, model, workspace, token usage, monetary spend (if permitted by token scope), unlinked-run share, and unreviewed merges.\n" +
            "3. Call get_project_detail for the highest-risk or most material project(s) before making project-specific recommendations.\n\n" +
            "Strict evidence rules:\n" +
            "- Cite exact project names, ProjectKeys, finding keys, run external IDs and figures directly from tool outputs.\n" +
            "- Never fabricate budgets, costs, token-to-hour conversions, or ROI percentages.\n" +
            "- Where commercials are excluded by token scope, budgets are null, hours are unpriced, agent runs are unlinked, or no outcome baseline exists, state that gap plainly and explain what must be captured before ROI can be claimed.\n" +
            "- Structure your response in British English under four headings: (1) Delivery progress & risks, (2) Cost & AI agent spend, (3) Evidence gaps & ROI readiness, and (4) Concrete recommendations.";

        return JsonRpcResult(idNode, new
        {
            description = "Master Programme Agent review of delivery progress, cost, AI agent usage and ROI readiness.",
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new
                    {
                        type = "text",
                        text = promptText
                    }
                }
            }
        });
    }

    private static McpHandleOutcome JsonRpcResult(JsonNode? idNode, object result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["result"] = JsonSerializer.SerializeToNode(result, JsonOptions)
        };
        return new McpHandleOutcome(false, envelope.ToJsonString(JsonOptions));
    }

    private static McpHandleOutcome JsonRpcError(JsonNode? idNode, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return new McpHandleOutcome(false, envelope.ToJsonString(JsonOptions));
    }
}
