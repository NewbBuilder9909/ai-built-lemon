using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Services.Integrations;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityVendorClient
{
    string ProviderId { get; }

    Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default);

    Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);
}

public interface IAgentActivityVendorClientRegistry
{
    IAgentActivityVendorClient? Find(string providerId);
}

public sealed class AgentActivityVendorClientRegistry(IEnumerable<IAgentActivityVendorClient> clients) : IAgentActivityVendorClientRegistry
{
    private readonly Dictionary<string, IAgentActivityVendorClient> byId =
        clients.ToDictionary(c => c.ProviderId, StringComparer.OrdinalIgnoreCase);

    public IAgentActivityVendorClient? Find(string providerId) =>
        byId.TryGetValue(providerId, out var client) ? client : null;
}

internal static class AgentActivityHttpHelpers
{
    public const int MaxResponseBytes = 5 * 1024 * 1024;
    private static readonly Regex SafeSlugRegex = new("^[A-Za-z0-9._-]{1,100}$", RegexOptions.Compiled);

    public static bool IsSafePathSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SafeSlugRegex.IsMatch(value.Trim()) && !value.Contains("..");

    public static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidOperationException("The vendor response exceeded the 5 MB safety limit.");
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    public static string DescribeHttpFailure(string vendorName, HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => $"{vendorName} rejected the API key (401 Unauthorized).",
        HttpStatusCode.Forbidden => $"{vendorName} refused access (403 Forbidden). Check that this key has the required organisation/admin usage scope.",
        HttpStatusCode.TooManyRequests => $"{vendorName} rate-limited the request (429 Too Many Requests). Try again shortly.",
        _ => $"{vendorName} returned HTTP {(int)status}."
    };

    public static string? JoinDistinctModels(IEnumerable<string?> models)
    {
        var distinct = models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0) return null;
        var joined = string.Join(", ", distinct);
        return joined.Length > 128 ? joined[..128] : joined;
    }

    public static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static long? TryGetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public static decimal? TryGetDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    public static DateTime? TryParseUtc(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : null;
}

/// <summary>Anthropic Admin API connector (Claude Code usage, Messages usage, Cost report).</summary>
public sealed class AnthropicAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "Anthropic";
    private const string AnthropicVersion = "2023-06-01";

    public string ProviderId => AgentActivityProviders.Anthropic;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var uri = new Uri($"https://api.anthropic.com/v1/organizations/usage_report/claude_code?starting_at={today}&limit=1");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (resp.IsSuccessStatusCode) return (true, "Verified against Anthropic Admin API.");

        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            var start = DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd'T'00:00:00'Z'", CultureInfo.InvariantCulture);
            var msgUri = new Uri($"https://api.anthropic.com/v1/organizations/usage_report/messages?starting_at={Uri.EscapeDataString(start)}&bucket_width=1d&limit=1");
            using var msgReq = BuildGet(msgUri, apiKey);
            using var msgResp = await http.SendAsync(msgReq, cancellationToken);
            return msgResp.IsSuccessStatusCode
                ? (true, "Verified against Anthropic Messages Usage Admin API.")
                : (false, AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", msgResp.StatusCode));
        }

        return (false, AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        var claudeCodePayloads = new List<string>();
        var startDay = fromUtc.Date;
        var endDay = toUtc.Date;

        for (var day = startDay; day <= endDay; day = day.AddDays(1))
        {
            var dateStr = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var ccUri = new Uri($"https://api.anthropic.com/v1/organizations/usage_report/claude_code?starting_at={dateStr}&limit=100");
            using var ccReq = BuildGet(ccUri, apiKey);
            using var ccResp = await http.SendAsync(ccReq, cancellationToken);
            if (ccResp.IsSuccessStatusCode)
            {
                claudeCodePayloads.Add(await AgentActivityHttpHelpers.ReadBoundedAsync(ccResp, cancellationToken));
            }
            else if (ccResp.StatusCode == HttpStatusCode.NotFound)
            {
                notes.Add("Anthropic Claude Code usage report returned 404 (no Claude Code seats or report not enabled).");
                break;
            }
            else
            {
                throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic Claude Code report", ccResp.StatusCode));
            }
        }

        var startIso = startDay.ToString("yyyy-MM-dd'T'00:00:00'Z'", CultureInfo.InvariantCulture);
        var endIso = endDay.AddDays(1).ToString("yyyy-MM-dd'T'00:00:00'Z'", CultureInfo.InvariantCulture);

        string? messagesPayload = null;
        var msgUri = new Uri($"https://api.anthropic.com/v1/organizations/usage_report/messages?starting_at={Uri.EscapeDataString(startIso)}&ending_at={Uri.EscapeDataString(endIso)}&bucket_width=1d&limit=31");
        using (var msgReq = BuildGet(msgUri, apiKey))
        using (var msgResp = await http.SendAsync(msgReq, cancellationToken))
        {
            if (msgResp.IsSuccessStatusCode) messagesPayload = await AgentActivityHttpHelpers.ReadBoundedAsync(msgResp, cancellationToken);
            else if (msgResp.StatusCode != HttpStatusCode.NotFound) notes.Add($"Anthropic Messages usage report skipped: {AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", msgResp.StatusCode)}");
        }

        string? costPayload = null;
        var costUri = new Uri($"https://api.anthropic.com/v1/organizations/cost_report?starting_at={Uri.EscapeDataString(startIso)}&ending_at={Uri.EscapeDataString(endIso)}&bucket_width=1d&limit=31");
        using (var costReq = BuildGet(costUri, apiKey))
        using (var costResp = await http.SendAsync(costReq, cancellationToken))
        {
            if (costResp.IsSuccessStatusCode) costPayload = await AgentActivityHttpHelpers.ReadBoundedAsync(costResp, cancellationToken);
            else if (costResp.StatusCode != HttpStatusCode.NotFound) notes.Add($"Anthropic Cost report skipped: {AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", costResp.StatusCode)}");
        }

        return MapResponses(claudeCodePayloads, messagesPayload, costPayload, toUtc, notes);
    }

    public static AgentActivityVendorFetchResult MapResponses(
        IReadOnlyList<string> claudeCodePayloads,
        string? messagesPayload,
        string? costPayload,
        DateTime asOfUtc,
        IReadOnlyList<string>? extraNotes = null)
    {
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var interactions = new Dictionary<string, AgentInteraction>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);
        var notes = new List<string>(extraNotes ?? []);

        foreach (var raw in claudeCodePayloads)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;

            var rowIndex = 0;
            foreach (var item in data.EnumerateArray())
            {
                rowIndex++;
                var dayUtc = AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(item, "date"))?.Date ?? asOfUtc.Date;
                var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var actorEmail = item.TryGetProperty("actor", out var actor) && actor.ValueKind == JsonValueKind.Object
                    ? AgentActivityHttpHelpers.TryGetString(actor, "email_address") ?? AgentActivityHttpHelpers.TryGetString(actor, "api_key_name")
                    : null;
                var actorBucket = string.IsNullOrWhiteSpace(actorEmail) ? $"row{rowIndex}" : AgentActivityHttpHelpers.ShortHash(actorEmail);
                var runId = $"anthropic:claude-code:{dayKey}:{actorBucket}";
                var modelsSeen = new List<string?>();

                if (item.TryGetProperty("tool_actions", out var tools) && tools.ValueKind == JsonValueKind.Object)
                {
                    var seq = 0;
                    foreach (var toolProp in tools.EnumerateObject())
                    {
                        if (toolProp.Value.ValueKind != JsonValueKind.Object) continue;
                        var accepted = AgentActivityHttpHelpers.TryGetLong(toolProp.Value, "accepted") ?? 0;
                        var rejected = AgentActivityHttpHelpers.TryGetLong(toolProp.Value, "rejected") ?? 0;
                        if (accepted == 0 && rejected == 0) continue;
                        seq++;
                        var intId = $"{runId}:tool:{toolProp.Name}";
                        interactions[intId] = new AgentInteraction(intId, runId, seq, $"{toolProp.Name} ({accepted} accepted, {rejected} rejected)", dayUtc);
                    }
                }

                if (item.TryGetProperty("model_breakdown", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    foreach (var mb in models.EnumerateArray())
                    {
                        var model = AgentActivityHttpHelpers.TryGetString(mb, "model");
                        if (!string.IsNullOrWhiteSpace(model)) modelsSeen.Add(model);
                        long? inputTokens = null;
                        long? outputTokens = null;
                        if (mb.TryGetProperty("tokens", out var tok) && tok.ValueKind == JsonValueKind.Object)
                        {
                            inputTokens = (AgentActivityHttpHelpers.TryGetLong(tok, "input") ?? 0)
                                          + (AgentActivityHttpHelpers.TryGetLong(tok, "cache_creation") ?? 0)
                                          + (AgentActivityHttpHelpers.TryGetLong(tok, "cache_read") ?? 0);
                            outputTokens = AgentActivityHttpHelpers.TryGetLong(tok, "output") ?? 0;
                        }

                        decimal? amount = null;
                        string? currency = null;
                        if (mb.TryGetProperty("estimated_cost", out var ec) && ec.ValueKind == JsonValueKind.Object)
                        {
                            var rawCents = AgentActivityHttpHelpers.TryGetDecimal(ec, "amount");
                            if (rawCents is not null)
                            {
                                amount = Math.Round(rawCents.Value / 100m, 4, MidpointRounding.AwayFromZero);
                                currency = (AgentActivityHttpHelpers.TryGetString(ec, "currency") ?? "USD").ToUpperInvariant();
                            }
                        }

                        if (inputTokens is not null || outputTokens is not null || amount is not null)
                        {
                            var costId = $"{runId}:cost:{model ?? "unknown"}";
                            costs[costId] = new AgentCost(costId, runId, null, inputTokens, outputTokens, amount, currency);
                        }
                    }
                }

                runs[runId] = new AgentRun(
                    runId, "Claude Code", "anthropic-admin-api", $"claude-code-{dayKey}-{actorBucket}",
                    "agent", "completed", null, dayUtc, dayUtc.AddDays(1).AddSeconds(-1),
                    AgentActivityHttpHelpers.JoinDistinctModels(modelsSeen));
            }
        }

        var costByDayModel = new Dictionary<string, (decimal Amount, string Currency)>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(costPayload))
        {
            using var costDoc = JsonDocument.Parse(costPayload);
            if (costDoc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var dayKey = (AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(bucket, "starting_at"))?.Date ?? asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = AgentActivityHttpHelpers.TryGetString(r, "model") ?? "";
                        var cents = AgentActivityHttpHelpers.TryGetDecimal(r, "amount");
                        var currency = (AgentActivityHttpHelpers.TryGetString(r, "currency") ?? "USD").ToUpperInvariant();
                        if (cents is null) continue;
                        var usd = Math.Round(cents.Value / 100m, 4, MidpointRounding.AwayFromZero);
                        var k = $"{dayKey}:{model}";
                        costByDayModel[k] = costByDayModel.TryGetValue(k, out var prev) ? (prev.Amount + usd, currency) : (usd, currency);
                    }
                }
            }
        }

        var matchedCostKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(messagesPayload))
        {
            using var msgDoc = JsonDocument.Parse(messagesPayload);
            if (msgDoc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var started = AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(bucket, "starting_at"));
                    var ended = AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(bucket, "ending_at"));
                    var dayKey = (started?.Date ?? asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;

                    var grouped = new Dictionary<string, (long InTok, long OutTok)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = AgentActivityHttpHelpers.TryGetString(r, "model") ?? "";
                        var uncached = AgentActivityHttpHelpers.TryGetLong(r, "uncached_input_tokens") ?? 0;
                        var cacheRead = AgentActivityHttpHelpers.TryGetLong(r, "cache_read_input_tokens") ?? 0;
                        long cacheCreate = 0;
                        if (r.TryGetProperty("cache_creation", out var ccObj) && ccObj.ValueKind == JsonValueKind.Object)
                        {
                            cacheCreate += AgentActivityHttpHelpers.TryGetLong(ccObj, "ephemeral_5m_input_tokens") ?? 0;
                            cacheCreate += AgentActivityHttpHelpers.TryGetLong(ccObj, "ephemeral_1h_input_tokens") ?? 0;
                        }
                        var outTok = AgentActivityHttpHelpers.TryGetLong(r, "output_tokens") ?? 0;
                        var prev = grouped.GetValueOrDefault(model);
                        grouped[model] = (prev.InTok + uncached + cacheRead + cacheCreate, prev.OutTok + outTok);
                    }

                    foreach (var (model, tok) in grouped)
                    {
                        var runId = $"anthropic:messages:{dayKey}:{(model.Length == 0 ? "unknown" : model)}";
                        runs[runId] = new AgentRun(runId, "Claude API", "anthropic-admin-api", $"messages-{dayKey}-{model}", "agent", "completed", null, started, ended, model.Length == 0 ? null : model);
                        var ck = $"{dayKey}:{model}";
                        decimal? amt = null;
                        string? cur = null;
                        if (costByDayModel.TryGetValue(ck, out var c)) { amt = c.Amount; cur = c.Currency; matchedCostKeys.Add(ck); }
                        costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, tok.InTok, tok.OutTok, amt, cur);
                    }
                }
            }
        }

        foreach (var (ck, c) in costByDayModel)
        {
            if (matchedCostKeys.Contains(ck)) continue;
            var parts = ck.Split(':', 2);
            var dayKey = parts[0];
            var model = parts.Length > 1 ? parts[1] : "";
            var runId = $"anthropic:cost:{dayKey}:{(model.Length == 0 ? "unknown" : model)}";
            var dayUtc = AgentActivityHttpHelpers.TryParseUtc(dayKey + "T00:00:00Z");
            runs.TryAdd(runId, new AgentRun(runId, "Claude API", "anthropic-admin-api", $"cost-{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc?.AddDays(1).AddSeconds(-1), model.Length == 0 ? null : model));
            costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, null, null, c.Amount, c.Currency);
        }

        notes.Add("Anthropic Admin API provides daily aggregates only; no prompts, code or work-item links are exposed or stored.");
        var document = new AgentActivityDocument(1, "Anthropic Admin API", asOfUtc, [], runs.Values.ToList(), interactions.Values.ToList(), costs.Values.ToList(), [], [], interactions.Count > 0, costs.Count > 0, notes);
        return new AgentActivityVendorFetchResult(document, $"Synced {runs.Count} Anthropic daily runs, {interactions.Count} tool-action records and {costs.Count} cost records.", notes);
    }

    private static HttpRequestMessage BuildGet(Uri uri, string apiKey)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }
}

/// <summary>Cursor Team/Enterprise Admin API connector (POST /teams/filtered-usage-events).</summary>
public sealed class CursorAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "Cursor";
    private static readonly Uri FilteredUsageEventsUri = new("https://api.cursor.com/teams/filtered-usage-events");

    public string ProviderId => AgentActivityProviders.Cursor;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        using var req = BuildPost(FilteredUsageEventsUri, apiKey, new { startDate = startMs, endDate = nowMs, page = 1, pageSize = 1 });
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against Cursor Admin API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("Cursor", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var startMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var endMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var pages = new List<string>();
        for (var page = 1; page <= 10; page++)
        {
            using var req = BuildPost(FilteredUsageEventsUri, apiKey, new { startDate = startMs, endDate = endMs, page, pageSize = 200 });
            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("Cursor", resp.StatusCode));
            var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
            pages.Add(body);
            using var doc = JsonDocument.Parse(body);
            var hasNext = doc.RootElement.TryGetProperty("pagination", out var pag) && pag.ValueKind == JsonValueKind.Object && pag.TryGetProperty("hasNextPage", out var hn) && hn.ValueKind == JsonValueKind.True;
            if (!hasNext) break;
        }

        return MapResponses(pages, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponses(IReadOnlyList<string> pagePayloads, DateTime asOfUtc)
    {
        var workItems = new Dictionary<string, AgentWorkItem>(StringComparer.Ordinal);
        var groupedRuns = new Dictionary<string, List<(DateTime? At, string? Model, string? Kind, string? ProjectId, string? ProjectName, string? Repo, string? PrNumber, long? InTok, long? OutTok, decimal? Usd)>>(StringComparer.Ordinal);

        foreach (var raw in pagePayloads)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("usageEvents", out var events) || events.ValueKind != JsonValueKind.Array) continue;

            var idx = 0;
            foreach (var ev in events.EnumerateArray())
            {
                idx++;
                var ts = ParseEpochMs(ev, "timestamp");
                var cloudAgentId = AgentActivityHttpHelpers.TryGetString(ev, "cloudAgentId");
                var conversationId = AgentActivityHttpHelpers.TryGetString(ev, "conversationId");
                var runKey = !string.IsNullOrWhiteSpace(cloudAgentId) ? $"cursor:cloud:{cloudAgentId}"
                    : !string.IsNullOrWhiteSpace(conversationId) ? $"cursor:conv:{conversationId}"
                    : $"cursor:event:{ts?.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) ?? idx.ToString(CultureInfo.InvariantCulture)}";

                var model = AgentActivityHttpHelpers.TryGetString(ev, "model");
                var kind = AgentActivityHttpHelpers.TryGetString(ev, "kind") ?? "usage_event";
                var projectId = AgentActivityHttpHelpers.TryGetString(ev, "projectId");
                var projectName = AgentActivityHttpHelpers.TryGetString(ev, "projectName");
                var repo = AgentActivityHttpHelpers.TryGetString(ev, "repo");
                var prNumber = ev.TryGetProperty("prNumber", out var prEl)
                    ? (prEl.ValueKind == JsonValueKind.Number ? prEl.GetRawText() : prEl.ValueKind == JsonValueKind.String ? prEl.GetString() : null)
                    : null;

                long? inTok = null;
                long? outTok = null;
                if (ev.TryGetProperty("tokenUsage", out var tu) && tu.ValueKind == JsonValueKind.Object)
                {
                    if (tu.TryGetProperty("inputTokens", out _) || tu.TryGetProperty("cacheWriteTokens", out _) || tu.TryGetProperty("cacheReadTokens", out _))
                        inTok = (AgentActivityHttpHelpers.TryGetLong(tu, "inputTokens") ?? 0) + (AgentActivityHttpHelpers.TryGetLong(tu, "cacheWriteTokens") ?? 0) + (AgentActivityHttpHelpers.TryGetLong(tu, "cacheReadTokens") ?? 0);
                    if (tu.TryGetProperty("outputTokens", out _)) outTok = AgentActivityHttpHelpers.TryGetLong(tu, "outputTokens") ?? 0;
                }

                decimal? usd = AgentActivityHttpHelpers.TryGetDecimal(ev, "chargedCents") is decimal cc ? Math.Round(cc / 100m, 4, MidpointRounding.AwayFromZero) : null;
                if (!groupedRuns.TryGetValue(runKey, out var list)) { list = []; groupedRuns[runKey] = list; }
                list.Add((ts, model, kind, projectId, projectName, repo, prNumber, inTok, outTok, usd));
            }
        }

        var runs = new List<AgentRun>();
        var interactions = new List<AgentInteraction>();
        var costs = new List<AgentCost>();
        var artifacts = new Dictionary<string, AgentArtifact>(StringComparer.Ordinal);

        foreach (var (runKey, events) in groupedRuns)
        {
            var ordered = events.OrderBy(e => e.At ?? DateTime.MaxValue).ToList();
            var started = ordered.Select(e => e.At).FirstOrDefault(t => t is not null);
            var completed = ordered.Select(e => e.At).LastOrDefault(t => t is not null);
            string? workItemId = null;
            var withProject = ordered.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.ProjectId) || !string.IsNullOrWhiteSpace(e.ProjectName));
            if (!string.IsNullOrWhiteSpace(withProject.ProjectId) || !string.IsNullOrWhiteSpace(withProject.ProjectName))
            {
                var pid = withProject.ProjectId ?? AgentActivityHttpHelpers.ShortHash(withProject.ProjectName!);
                workItemId = $"cursor:project:{pid}";
                workItems[workItemId] = new AgentWorkItem(workItemId, "Cursor", pid, withProject.ProjectName);
            }

            runs.Add(new AgentRun(runKey, "Cursor", "cursor-admin-api", runKey, "agent", "completed", workItemId, started, completed,
                AgentActivityHttpHelpers.JoinDistinctModels(ordered.Select(e => e.Model))));

            long totalIn = 0, totalOut = 0;
            bool hasIn = false, hasOut = false, hasUsd = false;
            decimal totalUsd = 0m;
            for (var i = 0; i < ordered.Count; i++)
            {
                var ev = ordered[i];
                interactions.Add(new AgentInteraction($"{runKey}:ev:{i + 1}", runKey, i + 1, string.IsNullOrWhiteSpace(ev.Model) ? ev.Kind : $"{ev.Kind} ({ev.Model})", ev.At));
                if (ev.InTok is not null) { totalIn += ev.InTok.Value; hasIn = true; }
                if (ev.OutTok is not null) { totalOut += ev.OutTok.Value; hasOut = true; }
                if (ev.Usd is not null) { totalUsd += ev.Usd.Value; hasUsd = true; }
                if (!string.IsNullOrWhiteSpace(ev.Repo) && !string.IsNullOrWhiteSpace(ev.PrNumber))
                {
                    var artId = $"{runKey}:pr:{ev.Repo}#{ev.PrNumber}";
                    artifacts[artId] = new AgentArtifact(artId, runKey, "pull_request", $"{ev.Repo}#{ev.PrNumber}");
                }
            }

            if (hasIn || hasOut || hasUsd)
            {
                costs.Add(new AgentCost($"{runKey}:cost", runKey, workItemId, hasIn ? totalIn : null, hasOut ? totalOut : null, hasUsd ? Math.Round(totalUsd, 4, MidpointRounding.AwayFromZero) : null, hasUsd ? "USD" : null));
            }
        }

        var notes = new List<string> { "Cursor Admin API events are grouped by cloudAgentId or conversationId. User emails are discarded (agents are tools, not staff). Prompts and code are never exposed by this endpoint." };
        var docModel = new AgentActivityDocument(1, "Cursor Admin API", asOfUtc, workItems.Values.ToList(), runs, interactions, costs, artifacts.Values.ToList(), [], interactions.Count > 0, costs.Count > 0, notes);
        return new AgentActivityVendorFetchResult(docModel, $"Synced {runs.Count} Cursor runs ({interactions.Count} usage events), {costs.Count} cost records and {artifacts.Count} PR artefacts.", notes);
    }

    private static HttpRequestMessage BuildPost(Uri uri, string apiKey, object payload)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:")));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return req;
    }

    private static DateTime? ParseEpochMs(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms)) return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return DateTimeOffset.FromUnixTimeMilliseconds(parsed).UtcDateTime;
        return null;
    }
}

/// <summary>OpenAI Organization Usage and Costs Admin API connector.</summary>
public sealed class OpenAiAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "OpenAI";

    public string ProviderId => AgentActivityProviders.OpenAi;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        var startUnix = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        var uri = new Uri($"https://api.openai.com/v1/organization/costs?start_time={startUnix}&limit=1");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against OpenAI Organization Admin API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("OpenAI", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var startUnix = new DateTimeOffset(DateTime.SpecifyKind(fromUtc.Date, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var endUnix = new DateTimeOffset(DateTime.SpecifyKind(toUtc.Date.AddDays(1), DateTimeKind.Utc)).ToUnixTimeSeconds();

        var usageUri = new Uri($"https://api.openai.com/v1/organization/usage/completions?start_time={startUnix}&end_time={endUnix}&bucket_width=1d&group_by=model&group_by=project_id&limit=31");
        string? usageBody;
        using (var req = BuildGet(usageUri, apiKey))
        using (var resp = await http.SendAsync(req, cancellationToken))
        {
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("OpenAI Usage API", resp.StatusCode));
            usageBody = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        }

        var costsUri = new Uri($"https://api.openai.com/v1/organization/costs?start_time={startUnix}&end_time={endUnix}&bucket_width=1d&group_by=line_item&group_by=project_id&limit=31");
        string? costsBody = null;
        using (var req = BuildGet(costsUri, apiKey))
        using (var resp = await http.SendAsync(req, cancellationToken))
        {
            if (resp.IsSuccessStatusCode) costsBody = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        }

        return MapResponses(usageBody, costsBody, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponses(string? usagePayload, string? costsPayload, DateTime asOfUtc)
    {
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var interactions = new Dictionary<string, AgentInteraction>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);
        var costLookup = new Dictionary<string, (decimal Amount, string Currency)>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(costsPayload))
        {
            using var doc = JsonDocument.Parse(costsPayload);
            if (doc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var startUnix = AgentActivityHttpHelpers.TryGetLong(bucket, "start_time");
                    var dayKey = (startUnix is not null ? DateTimeOffset.FromUnixTimeSeconds(startUnix.Value).UtcDateTime : asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        if (!r.TryGetProperty("amount", out var amtObj) || amtObj.ValueKind != JsonValueKind.Object) continue;
                        var val = AgentActivityHttpHelpers.TryGetDecimal(amtObj, "value");
                        if (val is null) continue;
                        var cur = (AgentActivityHttpHelpers.TryGetString(amtObj, "currency") ?? "USD").ToUpperInvariant();
                        var model = AgentActivityHttpHelpers.TryGetString(r, "model") ?? ExtractModelFromLineItem(AgentActivityHttpHelpers.TryGetString(r, "line_item")) ?? "";
                        var project = AgentActivityHttpHelpers.TryGetString(r, "project_id") ?? "org";
                        var key = $"{dayKey}:{project}:{model}";
                        costLookup[key] = costLookup.TryGetValue(key, out var prev) ? (prev.Amount + val.Value, cur) : (val.Value, cur);
                    }
                }
            }
        }

        var matchedCosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(usagePayload))
        {
            using var doc = JsonDocument.Parse(usagePayload);
            if (doc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var startUnix = AgentActivityHttpHelpers.TryGetLong(bucket, "start_time");
                    var endUnix = AgentActivityHttpHelpers.TryGetLong(bucket, "end_time");
                    var started = startUnix is not null ? DateTimeOffset.FromUnixTimeSeconds(startUnix.Value).UtcDateTime : (DateTime?)null;
                    var ended = endUnix is not null ? DateTimeOffset.FromUnixTimeSeconds(endUnix.Value).UtcDateTime : (DateTime?)null;
                    var dayKey = (started?.Date ?? asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = AgentActivityHttpHelpers.TryGetString(r, "model");
                        var project = AgentActivityHttpHelpers.TryGetString(r, "project_id") ?? "org";
                        var inTok = AgentActivityHttpHelpers.TryGetLong(r, "input_tokens");
                        var outTok = AgentActivityHttpHelpers.TryGetLong(r, "output_tokens");
                        var reqCount = AgentActivityHttpHelpers.TryGetLong(r, "num_model_requests");
                        var runId = $"openai:completions:{dayKey}:{project}:{(string.IsNullOrWhiteSpace(model) ? "unknown" : model)}";
                        runs[runId] = new AgentRun(runId, "OpenAI API", "openai-admin-api", $"completions-{dayKey}-{model}", "agent", "completed", null, started, ended, string.IsNullOrWhiteSpace(model) ? null : model);
                        if (reqCount is > 0) interactions[$"{runId}:requests"] = new AgentInteraction($"{runId}:requests", runId, 1, $"model_requests ({reqCount.Value})", started);
                        var ck = $"{dayKey}:{project}:{model ?? ""}";
                        decimal? amt = null;
                        string? cur = null;
                        if (costLookup.TryGetValue(ck, out var c)) { amt = Math.Round(c.Amount, 4, MidpointRounding.AwayFromZero); cur = c.Currency; matchedCosts.Add(ck); }
                        costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, inTok, outTok, amt, cur);
                    }
                }
            }
        }

        foreach (var (ck, c) in costLookup)
        {
            if (matchedCosts.Contains(ck)) continue;
            var parts = ck.Split(':');
            var dayKey = parts[0];
            var project = parts.Length > 1 ? parts[1] : "org";
            var model = parts.Length > 2 ? parts[2] : "";
            var runId = $"openai:cost:{dayKey}:{project}:{(model.Length == 0 ? "unknown" : model)}";
            var dayUtc = AgentActivityHttpHelpers.TryParseUtc(dayKey + "T00:00:00Z");
            runs.TryAdd(runId, new AgentRun(runId, "OpenAI API", "openai-admin-api", $"cost-{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc?.AddDays(1).AddSeconds(-1), model.Length == 0 ? null : model));
            costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, null, null, Math.Round(c.Amount, 4, MidpointRounding.AwayFromZero), c.Currency);
        }

        var notes = new List<string> { "OpenAI Organization Admin API reports daily API usage and cost buckets only; consumer ChatGPT chats, prompts and work-item links are not exposed." };
        var document = new AgentActivityDocument(1, "OpenAI Organization API", asOfUtc, [], runs.Values.ToList(), interactions.Values.ToList(), costs.Values.ToList(), [], [], interactions.Count > 0, costs.Count > 0, notes);
        return new AgentActivityVendorFetchResult(document, $"Synced {runs.Count} OpenAI daily usage buckets and {costs.Count} cost records.", notes);
    }

    private static HttpRequestMessage BuildGet(Uri uri, string apiKey)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static string? ExtractModelFromLineItem(string? lineItem)
    {
        if (string.IsNullOrWhiteSpace(lineItem)) return null;
        var comma = lineItem.IndexOf(',');
        return comma > 0 ? lineItem[..comma].Trim() : lineItem.Trim();
    }
}

/// <summary>OpenRouter Activity API connector (GET https://openrouter.ai/api/v1/activity).</summary>
public sealed class OpenRouterAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "OpenRouter";
    private static readonly Uri ActivityUri = new("https://openrouter.ai/api/v1/activity");

    public string ProviderId => AgentActivityProviders.OpenRouter;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(ActivityUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against OpenRouter Activity API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("OpenRouter", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(ActivityUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("OpenRouter", resp.StatusCode));
        var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        return MapResponse(body, fromUtc, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponse(string body, DateTime fromUtc, DateTime toUtc)
    {
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var interactions = new Dictionary<string, AgentInteraction>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rows.EnumerateArray())
            {
                var dateStr = AgentActivityHttpHelpers.TryGetString(r, "date");
                var dayUtc = AgentActivityHttpHelpers.TryParseUtc(dateStr)?.Date;
                if (dayUtc is not null && (dayUtc.Value < fromUtc.Date || dayUtc.Value > toUtc.Date)) continue;
                var dayKey = (dayUtc ?? toUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                var model = AgentActivityHttpHelpers.TryGetString(r, "model");
                var provider = AgentActivityHttpHelpers.TryGetString(r, "provider_name") ?? "openrouter";
                var endpointId = AgentActivityHttpHelpers.TryGetString(r, "endpoint_id") ?? AgentActivityHttpHelpers.ShortHash($"{provider}|{model}");
                var runId = $"openrouter:{dayKey}:{endpointId}";

                runs[runId] = new AgentRun(runId, "OpenRouter", "openrouter-api", $"{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc?.AddDays(1).AddSeconds(-1), string.IsNullOrWhiteSpace(model) ? null : model);

                var reqs = AgentActivityHttpHelpers.TryGetLong(r, "requests");
                if (reqs is > 0) interactions[$"{runId}:req"] = new AgentInteraction($"{runId}:req", runId, 1, $"requests ({reqs.Value}) via {provider}", dayUtc);

                var promptTok = AgentActivityHttpHelpers.TryGetLong(r, "prompt_tokens");
                var cachedTok = AgentActivityHttpHelpers.TryGetLong(r, "cached_tokens") ?? 0;
                var compTok = AgentActivityHttpHelpers.TryGetLong(r, "completion_tokens");
                var usageUsd = AgentActivityHttpHelpers.TryGetDecimal(r, "usage");
                var inTok = promptTok is not null ? promptTok.Value + cachedTok : (long?)null;
                if (inTok is not null || compTok is not null || usageUsd is not null)
                {
                    costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, inTok, compTok, usageUsd is null ? null : Math.Round(usageUsd.Value, 4, MidpointRounding.AwayFromZero), usageUsd is null ? null : "USD");
                }
            }
        }

        var notes = new List<string> { "OpenRouter /api/v1/activity returns daily aggregates by model and endpoint for the last 30 UTC days; prompts and work-item links are not exposed." };
        var docModel = new AgentActivityDocument(1, "OpenRouter Activity API", toUtc, [], runs.Values.ToList(), interactions.Values.ToList(), costs.Values.ToList(), [], [], interactions.Count > 0, costs.Count > 0, notes);
        return new AgentActivityVendorFetchResult(docModel, $"Synced {runs.Count} OpenRouter daily model buckets and {costs.Count} cost records.", notes);
    }

    private static HttpRequestMessage BuildGet(Uri uri, string apiKey)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }
}

/// <summary>xAI Management Billing API connector (POST https://management-api.x.ai/v1/billing/teams/{team_id}/usage).</summary>
public sealed class XaiAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "xAI";

    public string ProviderId => AgentActivityProviders.Xai;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        if (!AgentActivityHttpHelpers.IsSafePathSegment(scope))
            return (false, "Enter a valid xAI team ID (letters, numbers, hyphens or underscores).");
        var uri = new Uri($"https://management-api.x.ai/v1/billing/teams/{scope!.Trim()}/usage");
        var yesterday = DateTime.UtcNow.Date.AddDays(-1);
        using var req = BuildUsagePost(uri, apiKey, yesterday, DateTime.UtcNow.Date);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against xAI Management Billing API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("xAI", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        if (!AgentActivityHttpHelpers.IsSafePathSegment(scope))
            throw new InvalidOperationException("xAI team ID is missing or invalid.");
        var uri = new Uri($"https://management-api.x.ai/v1/billing/teams/{scope!.Trim()}/usage");
        using var req = BuildUsagePost(uri, apiKey, fromUtc.Date, toUtc.Date.AddDays(1));
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("xAI", resp.StatusCode));
        var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        return MapResponse(body, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponse(string body, DateTime asOfUtc)
    {
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("timeSeries", out var series) && series.ValueKind == JsonValueKind.Array)
        {
            foreach (var ts in series.EnumerateArray())
            {
                var label = ts.TryGetProperty("groupLabels", out var gl) && gl.ValueKind == JsonValueKind.Array && gl.GetArrayLength() > 0
                    ? gl[0].GetString()
                    : ts.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.Array && g.GetArrayLength() > 0
                        ? g[0].GetString()
                        : null;
                var model = string.IsNullOrWhiteSpace(label) ? null : label.Replace("Chat ", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (!ts.TryGetProperty("dataPoints", out var pts) || pts.ValueKind != JsonValueKind.Array) continue;

                foreach (var pt in pts.EnumerateArray())
                {
                    if (!pt.TryGetProperty("values", out var vals) || vals.ValueKind != JsonValueKind.Array || vals.GetArrayLength() == 0) continue;
                    var amount = vals[0].ValueKind == JsonValueKind.Number && vals[0].TryGetDecimal(out var d) ? d : 0m;
                    if (amount <= 0m) continue;
                    var dayUtc = AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(pt, "timestamp"))?.Date ?? asOfUtc.Date;
                    var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var runId = $"xai:{dayKey}:{AgentActivityHttpHelpers.ShortHash(model ?? "unknown")}";
                    runs[runId] = new AgentRun(runId, "xAI / Grok", "xai-management-api", $"{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc.AddDays(1).AddSeconds(-1), model);
                    costs[$"{runId}:cost"] = new AgentCost($"{runId}:cost", runId, null, null, null, Math.Round(amount, 4, MidpointRounding.AwayFromZero), "USD");
                }
            }
        }

        var notes = new List<string> { "xAI Management Billing API returns daily spend time series by model/description; prompts and work-item links are not exposed." };
        var docModel = new AgentActivityDocument(1, "xAI Management Billing API", asOfUtc, [], runs.Values.ToList(), [], costs.Values.ToList(), [], [], false, costs.Count > 0, notes);
        return new AgentActivityVendorFetchResult(docModel, $"Synced {runs.Count} xAI daily model buckets and {costs.Count} cost records.", notes);
    }

    private static HttpRequestMessage BuildUsagePost(Uri uri, string apiKey, DateTime startUtc, DateTime endUtc)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Post, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var payload = new
        {
            analyticsRequest = new
            {
                timeRange = new
                {
                    startTime = startUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    endTime = endUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    timezone = "Etc/GMT"
                },
                timeUnit = "TIME_UNIT_DAY",
                values = new[] { new { name = "usd", aggregation = "AGGREGATION_SUM" } },
                groupBy = new[] { "description" },
                filters = Array.Empty<object>()
            }
        };
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return req;
    }
}

/// <summary>GitHub Copilot Org Usage Metrics connector (GET https://api.github.com/orgs/{org}/copilot/metrics/reports/organization-28-day/latest).</summary>
public sealed class GitHubCopilotAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "GitHubCopilot";

    public string ProviderId => AgentActivityProviders.GitHubCopilot;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        if (!AgentActivityHttpHelpers.IsSafePathSegment(scope))
            return (false, "Enter a valid GitHub organisation slug.");
        var uri = new Uri($"https://api.github.com/orgs/{scope!.Trim()}/copilot/metrics/reports/organization-28-day/latest");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against GitHub Copilot organisation metrics API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("GitHub Copilot", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        if (!AgentActivityHttpHelpers.IsSafePathSegment(scope))
            throw new InvalidOperationException("GitHub organisation slug is missing or invalid.");
        var uri = new Uri($"https://api.github.com/orgs/{scope!.Trim()}/copilot/metrics/reports/organization-28-day/latest");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("GitHub Copilot", resp.StatusCode));
        var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        return MapResponse(body, scope!.Trim(), toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponse(string body, string org, DateTime asOfUtc)
    {
        var runs = new List<AgentRun>();
        var interactions = new List<AgentInteraction>();
        var notes = new List<string>();

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("report_start_day", out _))
        {
            var start = AgentActivityHttpHelpers.TryGetString(doc.RootElement, "report_start_day");
            var end = AgentActivityHttpHelpers.TryGetString(doc.RootElement, "report_end_day");
            var linksCount = doc.RootElement.TryGetProperty("download_links", out var dl) && dl.ValueKind == JsonValueKind.Array ? dl.GetArrayLength() : 0;
            notes.Add($"GitHub Copilot 28-day report ({start} to {end}) for org '{org}' is available with {linksCount} signed report file(s). Signed download hosts sit outside api.github.com and are not followed automatically.");
        }

        if (doc.RootElement.TryGetProperty("day_totals", out var days) && days.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in days.EnumerateArray())
            {
                var dayStr = AgentActivityHttpHelpers.TryGetString(d, "day");
                var dayUtc = AgentActivityHttpHelpers.TryParseUtc(dayStr)?.Date ?? asOfUtc.Date;
                var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (d.TryGetProperty("totals_by_model_feature", out var mf) && mf.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mf.EnumerateArray())
                    {
                        var model = AgentActivityHttpHelpers.TryGetString(m, "model");
                        var feature = AgentActivityHttpHelpers.TryGetString(m, "feature") ?? "copilot";
                        var gen = AgentActivityHttpHelpers.TryGetLong(m, "code_generation_activity_count") ?? 0;
                        var runId = $"copilot:{org}:{dayKey}:{feature}:{(string.IsNullOrWhiteSpace(model) ? "unknown" : model)}";
                        runs.Add(new AgentRun(runId, "GitHub Copilot", "github-copilot-api", $"{dayKey}-{feature}", "agent", "completed", null, dayUtc, dayUtc.AddDays(1).AddSeconds(-1), string.IsNullOrWhiteSpace(model) ? null : model));
                        if (gen > 0) interactions.Add(new AgentInteraction($"{runId}:gen", runId, 1, $"{feature} ({gen} generations)", dayUtc));
                    }
                }
            }
        }

        notes.Add("GitHub Copilot metrics do not expose per-run monetary cost or work-item links; cost remains Unknown.");
        var docModel = new AgentActivityDocument(1, $"GitHub Copilot ({org})", asOfUtc, [], runs, interactions, [], [], [], interactions.Count > 0, false, notes);
        var summary = runs.Count > 0
            ? $"Synced {runs.Count} GitHub Copilot daily model buckets for '{org}'."
            : $"Verified GitHub Copilot report availability for '{org}' (signed report download links require separate fetch outside api.github.com).";
        return new AgentActivityVendorFetchResult(docModel, summary, notes);
    }

    private static HttpRequestMessage BuildGet(Uri uri, string apiKey)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.ParseAdd("ProgrammePulse-AgentActivity/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return req;
    }
}

/// <summary>Windsurf Enterprise Cascade Analytics connector (POST https://server.codeium.com/api/v1/CascadeAnalytics).</summary>
public sealed class WindsurfAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "Windsurf";
    private static readonly Uri AnalyticsUri = new("https://server.codeium.com/api/v1/CascadeAnalytics");

    public string ProviderId => AgentActivityProviders.Windsurf;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        using var req = BuildPost(apiKey, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against Windsurf Cascade Analytics API.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("Windsurf", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        using var req = BuildPost(apiKey, fromUtc, toUtc);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("Windsurf", resp.StatusCode));
        var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        return MapResponse(body, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponse(string body, DateTime asOfUtc)
    {
        var runs = new List<AgentRun>();
        var interactions = new List<AgentInteraction>();

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("queryResults", out var qr) && qr.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var result in qr.EnumerateArray())
            {
                if (!result.TryGetProperty("cascadeRuns", out var cr) || cr.ValueKind != JsonValueKind.Object) continue;
                if (!cr.TryGetProperty("cascadeRuns", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in arr.EnumerateArray())
                {
                    idx++;
                    var dayUtc = AgentActivityHttpHelpers.TryParseUtc(AgentActivityHttpHelpers.TryGetString(item, "day"))?.Date ?? asOfUtc.Date;
                    var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var model = AgentActivityHttpHelpers.TryGetString(item, "model");
                    var msgs = AgentActivityHttpHelpers.TryGetLong(item, "messagesSent") ?? 0;
                    var runId = $"windsurf:{dayKey}:{(string.IsNullOrWhiteSpace(model) ? $"row{idx}" : model)}";
                    runs.Add(new AgentRun(runId, "Windsurf", "windsurf-analytics-api", $"{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc.AddDays(1).AddSeconds(-1), string.IsNullOrWhiteSpace(model) ? null : model));
                    if (msgs > 0) interactions.Add(new AgentInteraction($"{runId}:msgs", runId, 1, $"cascade_messages ({msgs})", dayUtc));
                }
            }
        }

        var notes = new List<string> { "Windsurf Cascade Analytics reports aggregated runs and model counts; prompts, monetary spend and work-item links are not exposed." };
        var docModel = new AgentActivityDocument(1, "Windsurf Cascade Analytics", asOfUtc, [], runs, interactions, [], [], [], interactions.Count > 0, false, notes);
        return new AgentActivityVendorFetchResult(docModel, $"Synced {runs.Count} Windsurf Cascade daily buckets.", notes);
    }

    private static HttpRequestMessage BuildPost(string serviceKey, DateTime fromUtc, DateTime toUtc)
    {
        OutboundEndpointPolicy.RequireAllowed(AnalyticsUri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Post, AnalyticsUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var payload = new
        {
            service_key = serviceKey,
            start_timestamp = fromUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            end_timestamp = toUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            query_requests = new[] { new { cascade_runs = new { } } }
        };
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return req;
    }
}

/// <summary>DeepSeek API connector (GET https://api.deepseek.com/user/balance).</summary>
public sealed class DeepSeekAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "DeepSeek";
    private static readonly Uri BalanceUri = new("https://api.deepseek.com/user/balance");

    public string ProviderId => AgentActivityProviders.DeepSeek;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, string? scope, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(BalanceUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode ? (true, "Verified against DeepSeek /user/balance.") : (false, AgentActivityHttpHelpers.DescribeHttpFailure("DeepSeek", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, string? scope, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(BalanceUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("DeepSeek", resp.StatusCode));
        var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        return MapBalanceResponse(body, toUtc);
    }

    public static AgentActivityVendorFetchResult MapBalanceResponse(string body, DateTime asOfUtc)
    {
        using var doc = JsonDocument.Parse(body);
        var isAvailable = doc.RootElement.TryGetProperty("is_available", out var av) && av.ValueKind == JsonValueKind.True;
        var balances = new List<string>();
        if (doc.RootElement.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
        {
            foreach (var info in infos.EnumerateArray())
            {
                var cur = AgentActivityHttpHelpers.TryGetString(info, "currency") ?? "USD";
                var tot = AgentActivityHttpHelpers.TryGetString(info, "total_balance") ?? "?";
                balances.Add($"{tot} {cur}");
            }
        }

        var balanceText = balances.Count > 0 ? string.Join(", ", balances) : "no balance entries returned";
        var summary = $"DeepSeek key verified (available: {(isAvailable ? "yes" : "no")}, balance: {balanceText}). No runs imported because DeepSeek exposes only current credit balance, not historical usage.";
        var notes = new List<string> { summary, "To import historical DeepSeek token usage and spend, export a billing CSV from the DeepSeek Platform console and upload it on the Import page." };
        var document = new AgentActivityDocument(1, "DeepSeek API", asOfUtc, [], [], [], [], [], [], false, false, notes);
        return new AgentActivityVendorFetchResult(document, summary, notes);
    }

    private static HttpRequestMessage BuildGet(Uri uri, string apiKey)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }
}
