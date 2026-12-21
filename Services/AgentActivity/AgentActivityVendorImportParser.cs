using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

/// <summary>
/// Parses vendor export files and local agent session logs into the same
/// allow-listed <see cref="AgentActivityDocument"/> used by the canonical JSON
/// import. Prompts, message bodies, tool inputs and outputs are never stored.
/// Model names are recorded only when explicitly stated by the source.
/// </summary>
public static class AgentActivityVendorImportParser
{
    public static AgentActivityParseResult ParseAuto(string content, string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (ext == ".jsonl") return ParseJsonl(content, fileName ?? "session.jsonl");
        if (ext == ".csv") return ParseVendorCsv(content, fileName ?? "export.csv");
        return ParseJsonAuto(content, fileName ?? "export.json");
    }

    /// <summary>
    /// Auto-detects JSON exports:
    /// - Cline taskHistory.json (JSON array with tokensIn/tokensOut/totalCost)
    /// - OpenCode session export (object with info + messages[].info.modelID/tokens)
    /// - Canonical AI Lemon JSON export (schemaVersion + runs)
    /// </summary>
    public static AgentActivityParseResult ParseJsonAuto(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new AgentActivityParseResult(null, ["The JSON file is empty."]);

        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return ParseClineTaskHistory(doc.RootElement);
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array
                && !doc.RootElement.TryGetProperty("runs", out _))
            {
                return ParseOpenCodeExport(doc.RootElement);
            }
        }
        catch (JsonException)
        {
            // Fall through to canonical parser which returns a structured error.
        }

        return AgentActivityParser.Parse(content);
    }

    /// <summary>
    /// Parses Cline taskHistory.json: keeps only id, ts, modelId, tokensIn, tokensOut, totalCost.
    /// Drops task prompt text and any other unrecognised fields.
    /// </summary>
    public static AgentActivityParseResult ParseClineTaskHistory(JsonElement root)
    {
        var runs = new List<AgentRun>();
        var costs = new List<AgentCost>();
        var dropped = 0;

        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = TryGetString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            if (item.TryGetProperty("task", out _)) dropped++;
            dropped += CountDroppedTextFields(item);

            DateTime? at = null;
            if (TryGetLong(item, "ts") is long tsMs && tsMs > 0)
                at = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime;

            var model = TryGetString(item, "modelId") ?? TryGetString(item, "model");
            var runId = $"cline:task:{id}";
            runs.Add(new AgentRun(runId, "Cline", "cline-task-history", id, "agent", "completed", null, at, at, string.IsNullOrWhiteSpace(model) ? null : model));

            var tokIn = TryGetLong(item, "tokensIn");
            var tokOut = TryGetLong(item, "tokensOut");
            var cost = TryGetDecimal(item, "totalCost");
            if (tokIn is not null || tokOut is not null || cost is not null)
            {
                costs.Add(new AgentCost($"{runId}:cost", runId, null, tokIn, tokOut, cost is null ? null : Math.Round(cost.Value, 4, MidpointRounding.AwayFromZero), cost is null ? null : "USD"));
            }
        }

        if (runs.Count == 0)
            return new AgentActivityParseResult(null, ["No valid Cline taskHistory.json entries were found."]);

        var notes = new List<string>
        {
            $"Imported {runs.Count} Cline task run(s) from taskHistory.json. Dropped {dropped} prompt/text field(s)."
        };
        return new AgentActivityParseResult(new AgentActivityDocument(1, "Cline taskHistory.json", DateTime.UtcNow, [], runs, [], costs, [], [], false, costs.Count > 0, notes), []);
    }

    /// <summary>
    /// Parses OpenCode session export JSON (opencode export): keeps session id, timestamps,
    /// explicit modelID (including Amazon Ergo or any configured model), tokens and cost.
    /// Drops all message parts and text.
    /// </summary>
    public static AgentActivityParseResult ParseOpenCodeExport(JsonElement root)
    {
        var info = root.GetProperty("info");
        var sessionId = TryGetString(info, "id") ?? "opencode-session";
        var runId = $"opencode:session:{sessionId}";
        var interactions = new List<AgentInteraction>();
        var modelsSeen = new List<string?>();
        long totalIn = 0, totalOut = 0;
        decimal totalCost = 0m;
        bool hasTokens = false, hasCost = false;
        DateTime? started = null, completed = null;
        var dropped = 0;

        if (info.TryGetProperty("title", out _)) dropped++;

        var messages = root.GetProperty("messages");
        foreach (var msg in messages.EnumerateArray())
        {
            if (msg.ValueKind != JsonValueKind.Object) continue;
            if (msg.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                dropped += parts.GetArrayLength();

            if (!msg.TryGetProperty("info", out var mInfo) || mInfo.ValueKind != JsonValueKind.Object) continue;
            var role = TryGetString(mInfo, "role") ?? "message";
            var model = TryGetString(mInfo, "modelID") ?? TryGetString(mInfo, "model");
            if (!string.IsNullOrWhiteSpace(model)) modelsSeen.Add(model);

            DateTime? ts = null;
            if (mInfo.TryGetProperty("time", out var tObj) && tObj.ValueKind == JsonValueKind.Object && TryGetLong(tObj, "created") is long createdMs)
            {
                ts = DateTimeOffset.FromUnixTimeMilliseconds(createdMs).UtcDateTime;
                started = started is null || ts < started ? ts : started;
                completed = completed is null || ts > completed ? ts : completed;
            }

            if (mInfo.TryGetProperty("tokens", out var tok) && tok.ValueKind == JsonValueKind.Object)
            {
                var inp = TryGetLong(tok, "input") ?? 0;
                var outp = TryGetLong(tok, "output") ?? 0;
                if (inp > 0 || outp > 0) { totalIn += inp; totalOut += outp; hasTokens = true; }
            }

            if (TryGetDecimal(mInfo, "cost") is decimal c && c > 0m)
            {
                totalCost += c;
                hasCost = true;
            }

            interactions.Add(new AgentInteraction($"{runId}:m:{interactions.Count + 1}", runId, interactions.Count + 1, string.IsNullOrWhiteSpace(model) ? role : $"{role} ({model})", ts));
        }

        var run = new AgentRun(runId, "OpenCode", "opencode-export", sessionId, "agent", "completed", null, started, completed, JoinDistinctModels(modelsSeen));
        var costs = new List<AgentCost>();
        if (hasTokens || hasCost)
        {
            costs.Add(new AgentCost($"{runId}:cost", runId, null, hasTokens ? totalIn : null, hasTokens ? totalOut : null, hasCost ? Math.Round(totalCost, 4, MidpointRounding.AwayFromZero) : null, hasCost ? "USD" : null));
        }

        var notes = new List<string>
        {
            $"Imported OpenCode session ({interactions.Count} message metadata event(s)). Dropped {dropped} message part/title field(s) — no prompts or output text were stored."
        };
        return new AgentActivityParseResult(new AgentActivityDocument(1, "OpenCode export", DateTime.UtcNow, [], [run], interactions, costs, [], [], interactions.Count > 0, costs.Count > 0, notes), []);
    }

    /// <summary>
    /// Parses JSONL logs from:
    /// - Amazon Bedrock Model Invocation Logs (modelId e.g. amazon.ergo-v1, input/output token counts; drops inputBodyJson/outputBodyJson)
    /// - Aider --analytics-log JSONL (event, properties.model, prompt_tokens, completion_tokens, cost)
    /// - Claude Code (~/.claude/projects/.../*.jsonl)
    /// - OpenAI Codex CLI (~/.codex/sessions/.../*.jsonl)
    /// </summary>
    public static AgentActivityParseResult ParseJsonl(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new AgentActivityParseResult(null, ["The JSONL file is empty."]);

        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sessions = new Dictionary<string, SessionAccumulator>(StringComparer.Ordinal);
        var droppedContentFields = 0;
        var invalidLines = 0;
        var fallbackSessionId = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(fallbackSessionId)) fallbackSessionId = "session";

        for (var i = 0; i < lines.Length; i++)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(lines[i]); }
            catch (JsonException) { invalidLines++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                droppedContentFields += CountDroppedTextFields(root);

                // 1. Amazon Bedrock Model Invocation Log (has modelId + schemaType/input/output)
                if (root.TryGetProperty("modelId", out var mIdEl) && mIdEl.ValueKind == JsonValueKind.String
                    && (root.TryGetProperty("input", out _) || root.TryGetProperty("output", out _) || root.TryGetProperty("requestId", out _)))
                {
                    var modelId = mIdEl.GetString()!;
                    var ts = TryParseUtc(TryGetString(root, "timestamp"));
                    var dayKey = (ts?.Date ?? DateTime.UtcNow.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var key = $"bedrock:inv:{dayKey}:{modelId}";
                    if (!sessions.TryGetValue(key, out var bAcc))
                    {
                        bAcc = new SessionAccumulator(key, "Amazon Bedrock", $"{dayKey}-{modelId}");
                        sessions[key] = bAcc;
                    }

                    bAcc.AddModel(modelId);
                    bAcc.RecordTimestamp(ts);

                    long inp = 0, outp = 0;
                    if (root.TryGetProperty("input", out var inpObj) && inpObj.ValueKind == JsonValueKind.Object)
                    {
                        if (inpObj.TryGetProperty("inputBodyJson", out _)) droppedContentFields++;
                        inp = TryGetLong(inpObj, "inputTokenCount") ?? 0;
                    }
                    if (root.TryGetProperty("output", out var outObj) && outObj.ValueKind == JsonValueKind.Object)
                    {
                        if (outObj.TryGetProperty("outputBodyJson", out _)) droppedContentFields++;
                        outp = TryGetLong(outObj, "outputTokenCount") ?? 0;
                    }
                    bAcc.AddTokens(inp, outp);
                    var op = TryGetString(root, "operation") ?? "InvokeModel";
                    bAcc.Interactions.Add(new AgentInteraction($"{key}:i:{bAcc.Interactions.Count + 1}", key, bAcc.Interactions.Count + 1, op, ts));
                    continue;
                }

                // 2. Aider --analytics-log JSONL (event + properties)
                if (root.TryGetProperty("event", out var evEl) && evEl.ValueKind == JsonValueKind.String
                    && root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    droppedContentFields += CountDroppedTextFields(props);
                    var evName = evEl.GetString() ?? "aider_event";
                    var ts = TryParseUtc(TryGetString(root, "time")) ?? (TryGetLong(root, "time") is long unix ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null);
                    var dayKey = (ts?.Date ?? DateTime.UtcNow.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var model = TryGetString(props, "main_model") ?? TryGetString(props, "model");
                    var key = $"aider:{dayKey}:{(string.IsNullOrWhiteSpace(model) ? fallbackSessionId : model)}";
                    if (!sessions.TryGetValue(key, out var aAcc))
                    {
                        aAcc = new SessionAccumulator(key, "Aider", $"{dayKey}-{model ?? fallbackSessionId}");
                        sessions[key] = aAcc;
                    }
                    aAcc.AddModel(model);
                    aAcc.RecordTimestamp(ts);
                    var pTok = TryGetLong(props, "prompt_tokens") ?? TryGetLong(props, "input_tokens") ?? 0;
                    var cTok = TryGetLong(props, "completion_tokens") ?? TryGetLong(props, "output_tokens") ?? 0;
                    aAcc.AddTokens(pTok, cTok);
                    if (TryGetDecimal(props, "cost") is decimal c && c > 0m) aAcc.AddCost(c, "USD");
                    aAcc.Interactions.Add(new AgentInteraction($"{key}:i:{aAcc.Interactions.Count + 1}", key, aAcc.Interactions.Count + 1, evName, ts));
                    continue;
                }

                // 3. Claude Code or OpenAI Codex CLI session JSONL
                var isClaude = root.TryGetProperty("sessionId", out _)
                               || (root.TryGetProperty("message", out var msgCheck) && msgCheck.ValueKind == JsonValueKind.Object && msgCheck.TryGetProperty("usage", out _));
                var isCodex = !isClaude && (root.TryGetProperty("payload", out _) || root.TryGetProperty("turn_id", out _) || root.TryGetProperty("token_count", out _) || root.TryGetProperty("session_id", out _));

                var tool = isCodex ? "OpenAI Codex CLI" : "Claude Code";
                var sessionId = TryGetString(root, "sessionId")
                                ?? TryGetString(root, "session_id")
                                ?? (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? TryGetString(p, "id") : null)
                                ?? fallbackSessionId;

                var sessionKey = $"{(isCodex ? "codex" : "claude-code")}:{sessionId}";
                if (!sessions.TryGetValue(sessionKey, out var acc))
                {
                    acc = new SessionAccumulator(sessionKey, tool, sessionId);
                    sessions[sessionKey] = acc;
                }

                var timestamp = TryParseUtc(TryGetString(root, "timestamp")) ?? TryParseUtc(TryGetString(root, "created_at"));
                acc.RecordTimestamp(timestamp);
                acc.AddModel(TryGetString(root, "model"));

                var kind = TryGetString(root, "type") ?? TryGetString(root, "event") ?? TryGetString(root, "role") ?? "turn";

                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    droppedContentFields += CountDroppedTextFields(m);
                    var model = TryGetString(m, "model");
                    acc.AddModel(model);
                    if (m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var inp = (TryGetLong(u, "input_tokens") ?? 0) + (TryGetLong(u, "cache_creation_input_tokens") ?? 0) + (TryGetLong(u, "cache_read_input_tokens") ?? 0);
                        acc.AddTokens(inp, TryGetLong(u, "output_tokens") ?? 0);
                    }
                    if (!string.IsNullOrWhiteSpace(model)) kind = $"{kind} ({model})";
                }
                else if (root.TryGetProperty("payload", out var pl) && pl.ValueKind == JsonValueKind.Object)
                {
                    droppedContentFields += CountDroppedTextFields(pl);
                    acc.AddModel(TryGetString(pl, "model"));
                    if (pl.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage", out var ttu) && ttu.ValueKind == JsonValueKind.Object)
                    {
                        acc.SetMaxTokens(TryGetLong(ttu, "input_tokens") ?? 0, TryGetLong(ttu, "output_tokens") ?? 0);
                    }
                    else if (pl.TryGetProperty("usage", out var pu) && pu.ValueKind == JsonValueKind.Object)
                    {
                        acc.AddTokens(TryGetLong(pu, "input_tokens") ?? 0, TryGetLong(pu, "output_tokens") ?? 0);
                    }
                }
                else if (root.TryGetProperty("usage", out var topU) && topU.ValueKind == JsonValueKind.Object)
                {
                    acc.AddTokens(TryGetLong(topU, "input_tokens") ?? 0, TryGetLong(topU, "output_tokens") ?? 0);
                }

                acc.Interactions.Add(new AgentInteraction($"{sessionKey}:i:{acc.Interactions.Count + 1}", sessionKey, acc.Interactions.Count + 1, kind, timestamp));
            }
        }

        if (sessions.Count == 0)
            return new AgentActivityParseResult(null, ["No valid Claude Code, Codex, Aider or Amazon Bedrock JSONL records were found."]);

        var runs = new List<AgentRun>();
        var interactions = new List<AgentInteraction>();
        var costs = new List<AgentCost>();

        foreach (var acc in sessions.Values)
        {
            runs.Add(new AgentRun(acc.RunId, acc.Tool, "local-jsonl-log", acc.SessionId, "agent", "completed", null, acc.StartedUtc, acc.CompletedUtc, JoinDistinctModels(acc.Models)));
            interactions.AddRange(acc.Interactions);
            if (acc.HasTokens || acc.HasCost)
            {
                costs.Add(new AgentCost($"{acc.RunId}:cost", acc.RunId, null, acc.HasTokens ? acc.InputTokens : null, acc.HasTokens ? acc.OutputTokens : null, acc.HasCost ? Math.Round(acc.CostAmount, 4, MidpointRounding.AwayFromZero) : null, acc.HasCost ? acc.Currency : null));
            }
        }

        var notes = new List<string>
        {
            $"Imported JSONL log ({runs.Count} run(s), {interactions.Count} interaction event(s)). Dropped {droppedContentFields} prompt/message/body field(s) — only metadata, explicit models and token/cost figures were kept."
        };
        if (invalidLines > 0) notes.Add($"Skipped {invalidLines} non-JSON line(s).");

        return new AgentActivityParseResult(new AgentActivityDocument(1, "JSONL log import", DateTime.UtcNow, [], runs, interactions, costs, [], [], interactions.Count > 0, costs.Count > 0, notes), []);
    }

    /// <summary>
    /// Parses billing/usage CSV exports:
    /// - AWS Cost and Usage Report (CUR) CSV for Amazon Bedrock (including Amazon Ergo)
    /// - Google Cloud Billing CSV for Google Gemini / Vertex AI
    /// - DeepSeek Platform usage/billing CSV
    /// </summary>
    public static AgentActivityParseResult ParseVendorCsv(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new AgentActivityParseResult(null, ["The CSV file is empty."]);

        var rows = ParseCsvRows(content);
        if (rows.Count < 2)
            return new AgentActivityParseResult(null, ["The CSV file needs a header row and at least one data row."]);

        var lower = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();

        // 1. AWS Cost and Usage Report (CUR) CSV for Amazon Bedrock (incl. Amazon Ergo)
        var awsProdIdx = FindHeader(lower, "line_item_product_code", "product_product_name", "lineitem/productcode", "product/productname");
        var awsCostIdx = FindHeader(lower, "line_item_unblended_cost", "lineitem/unblendedcost", "line_item_blended_cost", "cost");
        if (awsProdIdx >= 0 && awsCostIdx >= 0)
        {
            return ParseAwsBedrockCurCsv(rows, lower, awsProdIdx, awsCostIdx);
        }

        // 2. Google Cloud Billing CSV (Gemini / Generative Language / Vertex AI)
        var gcpServiceIdx = FindHeader(lower, "service description", "service");
        var gcpSkuIdx = FindHeader(lower, "sku description", "sku");
        var gcpCostIdx = FindHeader(lower, "cost", "cost ($)", "subtotal", "unrounded cost");
        if (gcpServiceIdx >= 0 && gcpSkuIdx >= 0 && gcpCostIdx >= 0)
        {
            return ParseGeminiBillingCsv(rows, lower, gcpServiceIdx, gcpSkuIdx, gcpCostIdx);
        }

        // 3. DeepSeek Platform usage/billing CSV
        var dsModelIdx = FindHeader(lower, "model", "model_name", "model name");
        var dsDateIdx = FindHeader(lower, "date", "usage_date", "day", "time", "created_at");
        if (dsModelIdx >= 0 && dsDateIdx >= 0)
        {
            return ParseDeepSeekCsv(rows, lower, dsDateIdx, dsModelIdx);
        }

        return new AgentActivityParseResult(null,
        [
            "Unrecognised CSV format. Supported CSV exports are AWS Cost and Usage Report CSV (Amazon Bedrock / Ergo), Google Cloud Billing CSV (Gemini) and DeepSeek Platform usage CSV."
        ]);
    }

    private static AgentActivityParseResult ParseAwsBedrockCurCsv(List<List<string>> rows, List<string> lowerHeaders, int prodIdx, int costIdx)
    {
        var dateIdx = FindHeader(lowerHeaders, "line_item_usage_start_date", "lineitem/usagestartdate", "usage_start_date", "date");
        var usageTypeIdx = FindHeader(lowerHeaders, "line_item_usage_type", "lineitem/usagetype", "usage_type");
        var descIdx = FindHeader(lowerHeaders, "line_item_line_item_description", "lineitem/lineitemdescription", "description");
        var curIdx = FindHeader(lowerHeaders, "line_item_currency_code", "lineitem/currencycode", "currency");
        var modelIdx = FindHeader(lowerHeaders, "product_model", "model", "model_id");

        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);
        var skippedNonBedrock = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var prod = GetCell(r, prodIdx);
            var usageType = usageTypeIdx >= 0 ? GetCell(r, usageTypeIdx) : "";
            var desc = descIdx >= 0 ? GetCell(r, descIdx) : "";
            var combined = $"{prod} {usageType} {desc}";
            if (!combined.Contains("bedrock", StringComparison.OrdinalIgnoreCase) && !combined.Contains("ergo", StringComparison.OrdinalIgnoreCase))
            {
                skippedNonBedrock++;
                continue;
            }

            var dt = dateIdx >= 0 ? TryParseUtc(GetCell(r, dateIdx))?.Date : null;
            var dayKey = dt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"row{i}";
            var explicitModel = modelIdx >= 0 && !string.IsNullOrWhiteSpace(GetCell(r, modelIdx))
                ? GetCell(r, modelIdx)
                : ExtractExplicitBedrockModel(usageType, desc);

            var costVal = ParseDecimal(GetCell(r, costIdx));
            var currency = curIdx >= 0 && !string.IsNullOrWhiteSpace(GetCell(r, curIdx)) ? GetCell(r, curIdx).Trim().ToUpperInvariant() : "USD";
            var slug = ShortHash($"{explicitModel ?? "unknown"}|{usageType}");
            var runId = $"bedrock:cur:{dayKey}:{slug}";

            runs.TryAdd(runId, new AgentRun(
                runId,
                "Amazon Bedrock",
                "aws-cur-csv",
                string.IsNullOrWhiteSpace(usageType) ? runId : usageType[..Math.Min(usageType.Length, 120)],
                "agent",
                "completed",
                null,
                dt,
                dt?.AddDays(1).AddSeconds(-1),
                explicitModel));

            if (costVal is not null)
            {
                var costId = $"{runId}:cost";
                if (costs.TryGetValue(costId, out var prev) && prev.Amount is not null)
                    costs[costId] = prev with { Amount = Math.Round(prev.Amount.Value + costVal.Value, 4, MidpointRounding.AwayFromZero) };
                else
                    costs[costId] = new AgentCost(costId, runId, null, null, null, Math.Round(costVal.Value, 4, MidpointRounding.AwayFromZero), currency);
            }
        }

        if (runs.Count == 0)
            return new AgentActivityParseResult(null, ["No Amazon Bedrock or Amazon Ergo rows were found in this AWS CUR CSV."]);

        var notes = new List<string>
        {
            $"Imported {runs.Count} Amazon Bedrock billing bucket(s) from AWS CUR CSV. Model names are recorded only where explicitly stated in the row; token counts remain Unknown."
        };
        if (skippedNonBedrock > 0) notes.Add($"Ignored {skippedNonBedrock} non-Bedrock AWS billing row(s).");

        return new AgentActivityParseResult(new AgentActivityDocument(1, "AWS CUR CSV (Amazon Bedrock)", DateTime.UtcNow, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes), []);
    }

    private static string? ExtractExplicitBedrockModel(string usageType, string description)
    {
        var text = $"{usageType} {description}";
        if (text.Contains("amazon.ergo", StringComparison.OrdinalIgnoreCase) || text.Contains("ergo", StringComparison.OrdinalIgnoreCase))
            return text.Contains("amazon.ergo", StringComparison.OrdinalIgnoreCase) ? "amazon.ergo" : "Amazon Ergo";
        if (text.Contains("claude", StringComparison.OrdinalIgnoreCase)) return "Claude (Bedrock)";
        if (text.Contains("nova", StringComparison.OrdinalIgnoreCase)) return "Amazon Nova (Bedrock)";
        if (text.Contains("llama", StringComparison.OrdinalIgnoreCase)) return "Llama (Bedrock)";
        if (text.Contains("deepseek", StringComparison.OrdinalIgnoreCase)) return "DeepSeek (Bedrock)";
        if (text.Contains("mistral", StringComparison.OrdinalIgnoreCase)) return "Mistral (Bedrock)";
        return null;
    }

    private static AgentActivityParseResult ParseGeminiBillingCsv(List<List<string>> rows, List<string> lowerHeaders, int serviceIdx, int skuIdx, int costIdx)
    {
        var dateIdx = FindHeader(lowerHeaders, "usage start time", "usage_start_time", "usage date", "date", "invoice month");
        var currencyIdx = FindHeader(lowerHeaders, "currency");
        var projectIdx = FindHeader(lowerHeaders, "project id", "project_id", "project name");

        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);
        var skippedNonGemini = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var service = GetCell(r, serviceIdx);
            var sku = GetCell(r, skuIdx);
            var combined = $"{service} {sku}";
            if (!combined.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("generative language", StringComparison.OrdinalIgnoreCase)
                && !combined.Contains("vertex ai", StringComparison.OrdinalIgnoreCase))
            {
                skippedNonGemini++;
                continue;
            }

            var dt = dateIdx >= 0 ? TryParseUtc(GetCell(r, dateIdx))?.Date : null;
            var dayKey = dt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"row{i}";
            var project = projectIdx >= 0 ? GetCell(r, projectIdx) : null;
            var costVal = ParseDecimal(GetCell(r, costIdx));
            var currency = currencyIdx >= 0 && !string.IsNullOrWhiteSpace(GetCell(r, currencyIdx)) ? GetCell(r, currencyIdx).Trim().ToUpperInvariant() : "USD";
            var explicitModel = sku.Contains("gemini", StringComparison.OrdinalIgnoreCase) ? sku[..Math.Min(sku.Length, 128)] : null;

            var skuSlug = ShortHash($"{project}|{sku}");
            var runId = $"gemini:billing:{dayKey}:{skuSlug}";
            runs.TryAdd(runId, new AgentRun(runId, "Google Gemini", "gcp-billing-csv", string.IsNullOrWhiteSpace(sku) ? runId : sku[..Math.Min(sku.Length, 120)], "agent", "completed", null, dt, dt?.AddDays(1).AddSeconds(-1), explicitModel));

            if (costVal is not null)
            {
                var costId = $"{runId}:cost";
                if (costs.TryGetValue(costId, out var prev) && prev.Amount is not null)
                    costs[costId] = prev with { Amount = Math.Round(prev.Amount.Value + costVal.Value, 4, MidpointRounding.AwayFromZero) };
                else
                    costs[costId] = new AgentCost(costId, runId, null, null, null, Math.Round(costVal.Value, 4, MidpointRounding.AwayFromZero), currency);
            }
        }

        if (runs.Count == 0)
            return new AgentActivityParseResult(null, ["No Gemini, Generative Language or Vertex AI rows were found in this Google Cloud Billing CSV."]);

        var notes = new List<string> { $"Imported {runs.Count} Google Gemini billing bucket(s) from Google Cloud Billing CSV. Token counts remain Unknown where the billing export only reports cost." };
        if (skippedNonGemini > 0) notes.Add($"Ignored {skippedNonGemini} non-Gemini Google Cloud Billing row(s).");
        return new AgentActivityParseResult(new AgentActivityDocument(1, "Google Cloud Billing CSV", DateTime.UtcNow, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes), []);
    }

    private static AgentActivityParseResult ParseDeepSeekCsv(List<List<string>> rows, List<string> lowerHeaders, int dateIdx, int modelIdx)
    {
        var inTokIdx = FindHeader(lowerHeaders, "input_tokens", "input tokens", "prompt_tokens", "prompt tokens");
        var outTokIdx = FindHeader(lowerHeaders, "output_tokens", "output tokens", "completion_tokens", "completion tokens");
        var costIdx = FindHeader(lowerHeaders, "cost", "amount", "total_cost", "total cost");
        var currencyIdx = FindHeader(lowerHeaders, "currency");

        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);

        for (var i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var model = GetCell(r, modelIdx);
            if (string.IsNullOrWhiteSpace(model)) continue;

            var dt = TryParseUtc(GetCell(r, dateIdx))?.Date;
            var dayKey = dt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"row{i}";
            var runId = $"deepseek:csv:{dayKey}:{model.Trim().ToLowerInvariant()}";

            runs.TryAdd(runId, new AgentRun(runId, "DeepSeek", "deepseek-csv", $"{dayKey}-{model.Trim()}", "agent", "completed", null, dt, dt?.AddDays(1).AddSeconds(-1), model.Trim()));

            var inTok = inTokIdx >= 0 ? ParseLong(GetCell(r, inTokIdx)) : null;
            var outTok = outTokIdx >= 0 ? ParseLong(GetCell(r, outTokIdx)) : null;
            var amt = costIdx >= 0 ? ParseDecimal(GetCell(r, costIdx)) : null;
            var cur = currencyIdx >= 0 && !string.IsNullOrWhiteSpace(GetCell(r, currencyIdx)) ? GetCell(r, currencyIdx).Trim().ToUpperInvariant() : (amt is not null ? "USD" : null);

            if (inTok is not null || outTok is not null || amt is not null)
            {
                var costId = $"{runId}:cost";
                if (costs.TryGetValue(costId, out var prev))
                {
                    costs[costId] = prev with
                    {
                        InputTokens = AddNullable(prev.InputTokens, inTok),
                        OutputTokens = AddNullable(prev.OutputTokens, outTok),
                        Amount = prev.Amount is not null && amt is not null ? Math.Round(prev.Amount.Value + amt.Value, 4, MidpointRounding.AwayFromZero) : prev.Amount ?? amt
                    };
                }
                else
                {
                    costs[costId] = new AgentCost(costId, runId, null, inTok, outTok, amt is null ? null : Math.Round(amt.Value, 4, MidpointRounding.AwayFromZero), cur);
                }
            }
        }

        if (runs.Count == 0)
            return new AgentActivityParseResult(null, ["No DeepSeek usage rows were found in this CSV."]);

        var notes = new List<string> { $"Imported {runs.Count} DeepSeek usage bucket(s) from CSV. Work-item links are not present in DeepSeek billing exports." };
        return new AgentActivityParseResult(new AgentActivityDocument(1, "DeepSeek Usage CSV", DateTime.UtcNow, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes), []);
    }

    private sealed class SessionAccumulator(string runId, string tool, string sessionId)
    {
        public string RunId { get; } = runId;
        public string Tool { get; } = tool;
        public string SessionId { get; } = sessionId;
        public DateTime? StartedUtc { get; private set; }
        public DateTime? CompletedUtc { get; private set; }
        public List<AgentInteraction> Interactions { get; } = [];
        public List<string?> Models { get; } = [];
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public bool HasTokens { get; private set; }
        public decimal CostAmount { get; private set; }
        public string? Currency { get; private set; }
        public bool HasCost { get; private set; }

        public void RecordTimestamp(DateTime? ts)
        {
            if (ts is null) return;
            StartedUtc = StartedUtc is null || ts < StartedUtc ? ts : StartedUtc;
            CompletedUtc = CompletedUtc is null || ts > CompletedUtc ? ts : CompletedUtc;
        }

        public void AddModel(string? model)
        {
            if (!string.IsNullOrWhiteSpace(model)) Models.Add(model.Trim());
        }

        public void AddTokens(long inp, long outp)
        {
            if (inp == 0 && outp == 0) return;
            InputTokens += inp;
            OutputTokens += outp;
            HasTokens = true;
        }

        public void SetMaxTokens(long inp, long outp)
        {
            if (inp == 0 && outp == 0) return;
            InputTokens = Math.Max(InputTokens, inp);
            OutputTokens = Math.Max(OutputTokens, outp);
            HasTokens = true;
        }

        public void AddCost(decimal amount, string currency)
        {
            CostAmount += amount;
            Currency = currency;
            HasCost = true;
        }
    }

    private static int CountDroppedTextFields(JsonElement obj)
    {
        var count = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name is "content" or "text" or "prompt" or "input" or "output" or "thinking" or "toolUseResult" or "summary" or "inputBodyJson" or "outputBodyJson")
                count++;
        }
        return count;
    }

    private static List<List<string>> ParseCsvRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString());
                cell.Clear();
                if (row.Any(s => !string.IsNullOrWhiteSpace(s))) rows.Add(row);
                row = [];
            }
            else cell.Append(c);
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            if (row.Any(s => !string.IsNullOrWhiteSpace(s))) rows.Add(row);
        }

        return rows;
    }

    private static int FindHeader(List<string> lowerHeaders, params string[] candidates)
    {
        foreach (var c in candidates)
        {
            var idx = lowerHeaders.FindIndex(h => h == c);
            if (idx >= 0) return idx;
        }
        return -1;
    }

    private static string GetCell(List<string> row, int idx) => idx >= 0 && idx < row.Count ? row[idx].Trim() : string.Empty;
    private static long? AddNullable(long? a, long? b) => a is null ? b : b is null ? a : a.Value + b.Value;
    private static string? TryGetString(JsonElement el, string prop) => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long? TryGetLong(JsonElement el, string prop) => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    private static decimal? TryGetDecimal(JsonElement el, string prop) => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
    private static long? ParseLong(string s) => long.TryParse(s.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static decimal? ParseDecimal(string s) => decimal.TryParse(s.Replace(",", "").Replace("$", "").Replace("£", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTime? TryParseUtc(string? s) => !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static string? JoinDistinctModels(IEnumerable<string?> models)
    {
        var distinct = models
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0) return null;
        var joined = string.Join(", ", distinct);
        return joined.Length > 128 ? joined[..128] : joined;
    }
}
