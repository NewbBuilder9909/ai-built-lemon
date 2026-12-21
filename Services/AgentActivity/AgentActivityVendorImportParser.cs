using System.Globalization;
using System.Text;
using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

/// <summary>
/// Parses vendor export files and local agent session logs into the same
/// allow-listed <see cref="AgentActivityDocument"/> used by the canonical JSON
/// import. Prompts, message bodies, tool inputs and outputs are never stored.
/// </summary>
public static class AgentActivityVendorImportParser
{
    public static AgentActivityParseResult ParseAuto(string content, string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".jsonl" => ParseSessionJsonl(content, fileName ?? "session.jsonl"),
            ".csv" => ParseVendorCsv(content, fileName ?? "export.csv"),
            _ => AgentActivityParser.Parse(content)
        };
    }

    /// <summary>
    /// Parses Claude Code (~/.claude/projects/.../*.jsonl) or OpenAI Codex CLI
    /// (~/.codex/sessions/.../*.jsonl) local session logs. Keeps only session id,
    /// timestamps, interaction kinds and token counts; drops all text content.
    /// </summary>
    public static AgentActivityParseResult ParseSessionJsonl(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new AgentActivityParseResult(null, ["The JSONL file is empty."]);
        }

        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sessions = new Dictionary<string, SessionAccumulator>(StringComparer.Ordinal);
        var droppedContentFields = 0;
        var invalidLines = 0;

        var fallbackSessionId = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(fallbackSessionId)) fallbackSessionId = "session";

        for (var i = 0; i < lines.Length; i++)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(lines[i]);
            }
            catch (JsonException)
            {
                invalidLines++;
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                // Count and drop any prompt / message content fields without storing them.
                droppedContentFields += CountDroppedTextFields(root);

                var isClaude = root.TryGetProperty("sessionId", out _)
                               || (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("usage", out _));
                var isCodex = !isClaude && (root.TryGetProperty("payload", out _) || root.TryGetProperty("turn_id", out _) || root.TryGetProperty("token_count", out _));

                var tool = isCodex ? "OpenAI Codex CLI" : "Claude Code";
                var sessionId = TryGetString(root, "sessionId")
                                ?? TryGetString(root, "session_id")
                                ?? (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? TryGetString(p, "id") : null)
                                ?? fallbackSessionId;

                var key = $"{(isCodex ? "codex" : "claude-code")}:{sessionId}";
                if (!sessions.TryGetValue(key, out var acc))
                {
                    acc = new SessionAccumulator(key, tool, sessionId);
                    sessions[key] = acc;
                }

                var ts = TryParseUtc(TryGetString(root, "timestamp"))
                         ?? TryParseUtc(TryGetString(root, "created_at"));
                if (ts is not null)
                {
                    acc.StartedUtc = acc.StartedUtc is null || ts < acc.StartedUtc ? ts : acc.StartedUtc;
                    acc.CompletedUtc = acc.CompletedUtc is null || ts > acc.CompletedUtc ? ts : acc.CompletedUtc;
                }

                var kind = TryGetString(root, "type")
                           ?? TryGetString(root, "event")
                           ?? TryGetString(root, "role")
                           ?? "turn";

                // Extract usage from Claude Code message.usage or top-level/payload usage for Codex.
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    droppedContentFields += CountDroppedTextFields(m);
                    if (m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var inp = (TryGetLong(u, "input_tokens") ?? 0)
                                  + (TryGetLong(u, "cache_creation_input_tokens") ?? 0)
                                  + (TryGetLong(u, "cache_read_input_tokens") ?? 0);
                        var outp = TryGetLong(u, "output_tokens") ?? 0;
                        acc.AddTokens(inp, outp);
                    }

                    var model = TryGetString(m, "model");
                    if (!string.IsNullOrWhiteSpace(model)) kind = $"{kind} ({model})";
                }
                else if (root.TryGetProperty("payload", out var pl) && pl.ValueKind == JsonValueKind.Object)
                {
                    droppedContentFields += CountDroppedTextFields(pl);
                    if (pl.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage", out var ttu) && ttu.ValueKind == JsonValueKind.Object)
                    {
                        var inp = TryGetLong(ttu, "input_tokens") ?? 0;
                        var outp = TryGetLong(ttu, "output_tokens") ?? 0;
                        acc.SetMaxTokens(inp, outp);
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

                acc.Interactions.Add(new AgentInteraction($"{key}:i:{acc.Interactions.Count + 1}", key, acc.Interactions.Count + 1, kind, ts));
            }
        }

        if (sessions.Count == 0)
        {
            return new AgentActivityParseResult(null, ["No valid Claude Code or Codex JSONL session records were found."]);
        }

        var runs = new List<AgentRun>();
        var interactions = new List<AgentInteraction>();
        var costs = new List<AgentCost>();

        foreach (var acc in sessions.Values)
        {
            runs.Add(new AgentRun(
                acc.RunId,
                acc.Tool,
                "local-session-log",
                acc.SessionId,
                "agent",
                "completed",
                WorkItemExternalId: null,
                acc.StartedUtc,
                acc.CompletedUtc));

            interactions.AddRange(acc.Interactions);
            if (acc.HasTokens)
            {
                costs.Add(new AgentCost($"{acc.RunId}:cost", acc.RunId, null, acc.InputTokens, acc.OutputTokens, Amount: null, Currency: null));
            }
        }

        var notes = new List<string>
        {
            $"Imported local session log ({runs.Count} session(s), {interactions.Count} interaction events). Dropped {droppedContentFields} prompt/message/content field(s) — only metadata and token counts were kept."
        };
        if (invalidLines > 0)
        {
            notes.Add($"Skipped {invalidLines} non-JSON line(s).");
        }

        var docModel = new AgentActivityDocument(1, "Local session log", DateTime.UtcNow, [], runs, interactions, costs, [], [], interactions.Count > 0, costs.Count > 0, notes);
        return new AgentActivityParseResult(docModel, []);
    }

    /// <summary>
    /// Parses Google Cloud Billing CSV exports (filtering Gemini / Generative Language /
    /// Vertex AI SKUs) or DeepSeek Platform usage/billing CSV exports.
    /// </summary>
    public static AgentActivityParseResult ParseVendorCsv(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new AgentActivityParseResult(null, ["The CSV file is empty."]);
        }

        var rows = ParseCsvRows(content);
        if (rows.Count < 2)
        {
            return new AgentActivityParseResult(null, ["The CSV file needs a header row and at least one data row."]);
        }

        var headers = rows[0].Select(h => h.Trim()).ToList();
        var lower = headers.Select(h => h.ToLowerInvariant()).ToList();

        // Detect Google Cloud Billing CSV (Service description / SKU description / Cost)
        var gcpServiceIdx = FindHeader(lower, "service description", "service");
        var gcpSkuIdx = FindHeader(lower, "sku description", "sku");
        var gcpCostIdx = FindHeader(lower, "cost", "cost ($)", "subtotal", "unrounded cost");

        if (gcpServiceIdx >= 0 && gcpSkuIdx >= 0 && gcpCostIdx >= 0)
        {
            return ParseGeminiBillingCsv(rows, lower, gcpServiceIdx, gcpSkuIdx, gcpCostIdx);
        }

        // Detect DeepSeek Platform usage/billing CSV (Date + Model + Tokens/Cost)
        var dsModelIdx = FindHeader(lower, "model", "model_name", "model name");
        var dsDateIdx = FindHeader(lower, "date", "usage_date", "day", "time", "created_at");
        if (dsModelIdx >= 0 && dsDateIdx >= 0)
        {
            return ParseDeepSeekCsv(rows, lower, dsDateIdx, dsModelIdx);
        }

        return new AgentActivityParseResult(null,
        [
            "Unrecognised CSV format. Supported CSV exports are Google Cloud Billing CSV (Service description, SKU description, Cost) for Gemini and DeepSeek Platform usage CSV (Date, Model, Input tokens, Output tokens, Cost)."
        ]);
    }

    private static AgentActivityParseResult ParseGeminiBillingCsv(
        List<List<string>> rows,
        List<string> lowerHeaders,
        int serviceIdx,
        int skuIdx,
        int costIdx)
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

            var dateRaw = dateIdx >= 0 ? GetCell(r, dateIdx) : null;
            var dt = TryParseUtc(dateRaw)?.Date;
            var dayKey = dt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"row{i}";
            var project = projectIdx >= 0 ? GetCell(r, projectIdx) : null;
            var costVal = ParseDecimal(GetCell(r, costIdx));
            var currency = currencyIdx >= 0 ? GetCell(r, currencyIdx) : null;
            if (string.IsNullOrWhiteSpace(currency)) currency = "USD";
            currency = currency.Trim().ToUpperInvariant();

            var skuSlug = AgentActivityHttpHelpers.ShortHash($"{project}|{sku}");
            var runId = $"gemini:billing:{dayKey}:{skuSlug}";
            if (!runs.ContainsKey(runId))
            {
                runs[runId] = new AgentRun(
                    runId,
                    "Google Gemini",
                    "gcp-billing-csv",
                    string.IsNullOrWhiteSpace(sku) ? runId : sku[..Math.Min(sku.Length, 120)],
                    "agent",
                    "completed",
                    WorkItemExternalId: null,
                    StartedUtc: dt,
                    CompletedUtc: dt?.AddDays(1).AddSeconds(-1));
            }

            if (costVal is not null)
            {
                var costId = $"{runId}:cost";
                if (costs.TryGetValue(costId, out var prev) && prev.Amount is not null)
                {
                    costs[costId] = prev with { Amount = Math.Round(prev.Amount.Value + costVal.Value, 4, MidpointRounding.AwayFromZero) };
                }
                else
                {
                    costs[costId] = new AgentCost(costId, runId, null, InputTokens: null, OutputTokens: null, Math.Round(costVal.Value, 4, MidpointRounding.AwayFromZero), currency);
                }
            }
        }

        if (runs.Count == 0)
        {
            return new AgentActivityParseResult(null, ["No Gemini, Generative Language or Vertex AI rows were found in this Google Cloud Billing CSV."]);
        }

        var notes = new List<string>
        {
            $"Imported {runs.Count} Google Gemini billing bucket(s) from Google Cloud Billing CSV. Token counts remain Unknown where the billing export only reports cost.",
        };
        if (skippedNonGemini > 0)
        {
            notes.Add($"Ignored {skippedNonGemini} non-Gemini Google Cloud Billing row(s).");
        }

        var docModel = new AgentActivityDocument(1, "Google Cloud Billing CSV", DateTime.UtcNow, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes);
        return new AgentActivityParseResult(docModel, []);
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
            var dateRaw = GetCell(r, dateIdx);
            var model = GetCell(r, modelIdx);
            if (string.IsNullOrWhiteSpace(model)) continue;

            var dt = TryParseUtc(dateRaw)?.Date;
            var dayKey = dt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? $"row{i}";
            var runId = $"deepseek:csv:{dayKey}:{model.Trim().ToLowerInvariant()}";

            runs.TryAdd(runId, new AgentRun(
                runId,
                "DeepSeek",
                "deepseek-csv",
                $"{dayKey}-{model.Trim()}",
                "agent",
                "completed",
                WorkItemExternalId: null,
                StartedUtc: dt,
                CompletedUtc: dt?.AddDays(1).AddSeconds(-1)));

            var inTok = inTokIdx >= 0 ? ParseLong(GetCell(r, inTokIdx)) : null;
            var outTok = outTokIdx >= 0 ? ParseLong(GetCell(r, outTokIdx)) : null;
            var amt = costIdx >= 0 ? ParseDecimal(GetCell(r, costIdx)) : null;
            var cur = currencyIdx >= 0 ? GetCell(r, currencyIdx) : null;
            if (amt is not null && string.IsNullOrWhiteSpace(cur)) cur = "USD";

            if (inTok is not null || outTok is not null || amt is not null)
            {
                var costId = $"{runId}:cost";
                if (costs.TryGetValue(costId, out var prev))
                {
                    costs[costId] = prev with
                    {
                        InputTokens = AddNullable(prev.InputTokens, inTok),
                        OutputTokens = AddNullable(prev.OutputTokens, outTok),
                        Amount = prev.Amount is not null && amt is not null
                            ? Math.Round(prev.Amount.Value + amt.Value, 4, MidpointRounding.AwayFromZero)
                            : prev.Amount ?? amt
                    };
                }
                else
                {
                    costs[costId] = new AgentCost(costId, runId, null, inTok, outTok, amt is null ? null : Math.Round(amt.Value, 4, MidpointRounding.AwayFromZero), cur?.Trim().ToUpperInvariant());
                }
            }
        }

        if (runs.Count == 0)
        {
            return new AgentActivityParseResult(null, ["No DeepSeek usage rows were found in this CSV."]);
        }

        var notes = new List<string>
        {
            $"Imported {runs.Count} DeepSeek usage bucket(s) from CSV. Work-item links are not present in DeepSeek billing exports."
        };
        var docModel = new AgentActivityDocument(1, "DeepSeek Usage CSV", DateTime.UtcNow, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes);
        return new AgentActivityParseResult(docModel, []);
    }

    private sealed class SessionAccumulator(string runId, string tool, string sessionId)
    {
        public string RunId { get; } = runId;
        public string Tool { get; } = tool;
        public string SessionId { get; } = sessionId;
        public DateTime? StartedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }
        public List<AgentInteraction> Interactions { get; } = [];
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public bool HasTokens { get; private set; }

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
    }

    private static int CountDroppedTextFields(JsonElement obj)
    {
        var count = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name is "content" or "text" or "prompt" or "input" or "output" or "thinking" or "toolUseResult" or "summary")
            {
                count++;
            }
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

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? TryGetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static long? ParseLong(string s) =>
        long.TryParse(s.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static decimal? ParseDecimal(string s) =>
        decimal.TryParse(s.Replace(",", "").Replace("$", "").Replace("£", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTime? TryParseUtc(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : null;
}
