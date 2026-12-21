using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Services.Integrations;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityVendorClient
{
    string ProviderId { get; }

    Task<(bool Ok, string Message)> VerifyAsync(string apiKey, CancellationToken cancellationToken = default);

    Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);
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

    public static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidOperationException("The vendor response exceeded the 5 MB safety limit.");
            }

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
        HttpStatusCode.Forbidden => $"{vendorName} refused access (403 Forbidden). Check that this is an organisation/team Admin API key with usage permissions.",
        HttpStatusCode.TooManyRequests => $"{vendorName} rate-limited the request (429 Too Many Requests). Try again shortly.",
        _ => $"{vendorName} returned HTTP {(int)status}."
    };
}

/// <summary>
/// Anthropic Admin API connector:
/// - GET https://api.anthropic.com/v1/organizations/usage_report/claude_code
/// - GET https://api.anthropic.com/v1/organizations/usage_report/messages
/// - GET https://api.anthropic.com/v1/organizations/cost_report
/// </summary>
public sealed class AnthropicAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "Anthropic";
    private const string AnthropicVersion = "2023-06-01";

    public string ProviderId => AgentActivityProviders.Anthropic;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var uri = new Uri($"https://api.anthropic.com/v1/organizations/usage_report/claude_code?starting_at={today}&limit=1");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (resp.IsSuccessStatusCode)
        {
            return (true, "Verified against Anthropic Admin API.");
        }

        // Some orgs without Claude Code seats still have Messages Usage API access; fall back to verifying messages usage.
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

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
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
            if (msgResp.IsSuccessStatusCode)
            {
                messagesPayload = await AgentActivityHttpHelpers.ReadBoundedAsync(msgResp, cancellationToken);
            }
            else if (msgResp.StatusCode != HttpStatusCode.NotFound)
            {
                notes.Add($"Anthropic Messages usage report skipped: {AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", msgResp.StatusCode)}");
            }
        }

        string? costPayload = null;
        var costUri = new Uri($"https://api.anthropic.com/v1/organizations/cost_report?starting_at={Uri.EscapeDataString(startIso)}&ending_at={Uri.EscapeDataString(endIso)}&bucket_width=1d&limit=31");
        using (var costReq = BuildGet(costUri, apiKey))
        using (var costResp = await http.SendAsync(costReq, cancellationToken))
        {
            if (costResp.IsSuccessStatusCode)
            {
                costPayload = await AgentActivityHttpHelpers.ReadBoundedAsync(costResp, cancellationToken);
            }
            else if (costResp.StatusCode != HttpStatusCode.NotFound)
            {
                notes.Add($"Anthropic Cost report skipped: {AgentActivityHttpHelpers.DescribeHttpFailure("Anthropic", costResp.StatusCode)}");
            }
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
                var dateStr = TryGetString(item, "date");
                var dayUtc = TryParseUtc(dateStr)?.Date ?? asOfUtc.Date;
                var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                // Never store user email or map to staff; hash opaque actor identifier only to avoid collisions.
                var actorEmail = item.TryGetProperty("actor", out var actor) && actor.ValueKind == JsonValueKind.Object
                    ? TryGetString(actor, "email_address") ?? TryGetString(actor, "api_key_name")
                    : null;
                var actorBucket = string.IsNullOrWhiteSpace(actorEmail) ? $"row{rowIndex}" : AgentActivityHttpHelpers.ShortHash(actorEmail);

                var runId = $"anthropic:claude-code:{dayKey}:{actorBucket}";
                runs[runId] = new AgentRun(
                    runId,
                    "Claude Code",
                    "anthropic-admin-api",
                    $"claude-code-{dayKey}-{actorBucket}",
                    "agent",
                    "completed",
                    WorkItemExternalId: null,
                    StartedUtc: dayUtc,
                    CompletedUtc: dayUtc.AddDays(1).AddSeconds(-1));

                // Tool actions recorded as metadata interactions only (counts, never prompts/code).
                if (item.TryGetProperty("tool_actions", out var tools) && tools.ValueKind == JsonValueKind.Object)
                {
                    var seq = 0;
                    foreach (var toolProp in tools.EnumerateObject())
                    {
                        if (toolProp.Value.ValueKind != JsonValueKind.Object) continue;
                        var accepted = TryGetLong(toolProp.Value, "accepted") ?? 0;
                        var rejected = TryGetLong(toolProp.Value, "rejected") ?? 0;
                        if (accepted == 0 && rejected == 0) continue;
                        seq++;
                        var intId = $"{runId}:tool:{toolProp.Name}";
                        interactions[intId] = new AgentInteraction(
                            intId,
                            runId,
                            seq,
                            $"{toolProp.Name} ({accepted} accepted, {rejected} rejected)",
                            dayUtc);
                    }
                }

                // Model breakdown: tokens and estimated_cost (in cents per Anthropic Admin API).
                if (item.TryGetProperty("model_breakdown", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    foreach (var mb in models.EnumerateArray())
                    {
                        var model = TryGetString(mb, "model") ?? "unknown";
                        long? inputTokens = null;
                        long? outputTokens = null;
                        if (mb.TryGetProperty("tokens", out var tok) && tok.ValueKind == JsonValueKind.Object)
                        {
                            var inp = TryGetLong(tok, "input") ?? 0;
                            var cc = TryGetLong(tok, "cache_creation") ?? 0;
                            var cr = TryGetLong(tok, "cache_read") ?? 0;
                            var outp = TryGetLong(tok, "output") ?? 0;
                            inputTokens = inp + cc + cr;
                            outputTokens = outp;
                        }

                        decimal? amount = null;
                        string? currency = null;
                        if (mb.TryGetProperty("estimated_cost", out var ec) && ec.ValueKind == JsonValueKind.Object)
                        {
                            var rawCents = TryGetDecimal(ec, "amount");
                            if (rawCents is not null)
                            {
                                amount = Math.Round(rawCents.Value / 100m, 4, MidpointRounding.AwayFromZero);
                                currency = (TryGetString(ec, "currency") ?? "USD").ToUpperInvariant();
                            }
                        }

                        if (inputTokens is not null || outputTokens is not null || amount is not null)
                        {
                            var costId = $"{runId}:cost:{model}";
                            costs[costId] = new AgentCost(costId, runId, null, inputTokens, outputTokens, amount, currency);
                        }
                    }
                }
            }
        }

        // Messages API daily usage buckets
        var costByDayModel = new Dictionary<string, (decimal Amount, string Currency)>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(costPayload))
        {
            using var costDoc = JsonDocument.Parse(costPayload);
            if (costDoc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var dayUtc = TryParseUtc(TryGetString(bucket, "starting_at"))?.Date ?? asOfUtc.Date;
                    var dayKey = dayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = TryGetString(r, "model") ?? "all";
                        var cents = TryGetDecimal(r, "amount");
                        var currency = (TryGetString(r, "currency") ?? "USD").ToUpperInvariant();
                        if (cents is null) continue;
                        var usd = Math.Round(cents.Value / 100m, 4, MidpointRounding.AwayFromZero);
                        var k = $"{dayKey}:{model}";
                        costByDayModel[k] = costByDayModel.TryGetValue(k, out var prev)
                            ? (prev.Amount + usd, currency)
                            : (usd, currency);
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
                    var started = TryParseUtc(TryGetString(bucket, "starting_at"));
                    var ended = TryParseUtc(TryGetString(bucket, "ending_at"));
                    var dayKey = (started?.Date ?? asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;

                    var grouped = new Dictionary<string, (long InTok, long OutTok)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = TryGetString(r, "model") ?? "unknown";
                        var uncached = TryGetLong(r, "uncached_input_tokens") ?? 0;
                        var cacheRead = TryGetLong(r, "cache_read_input_tokens") ?? 0;
                        long cacheCreate = 0;
                        if (r.TryGetProperty("cache_creation", out var ccObj) && ccObj.ValueKind == JsonValueKind.Object)
                        {
                            cacheCreate += TryGetLong(ccObj, "ephemeral_5m_input_tokens") ?? 0;
                            cacheCreate += TryGetLong(ccObj, "ephemeral_1h_input_tokens") ?? 0;
                        }
                        var outTok = TryGetLong(r, "output_tokens") ?? 0;
                        var prev = grouped.GetValueOrDefault(model);
                        grouped[model] = (prev.InTok + uncached + cacheRead + cacheCreate, prev.OutTok + outTok);
                    }

                    foreach (var (model, tok) in grouped)
                    {
                        var runId = $"anthropic:messages:{dayKey}:{model}";
                        runs[runId] = new AgentRun(
                            runId,
                            "Claude API",
                            "anthropic-admin-api",
                            $"messages-{dayKey}-{model}",
                            "agent",
                            "completed",
                            WorkItemExternalId: null,
                            StartedUtc: started,
                            CompletedUtc: ended);

                        var ck = $"{dayKey}:{model}";
                        decimal? amt = null;
                        string? cur = null;
                        if (costByDayModel.TryGetValue(ck, out var c))
                        {
                            amt = c.Amount;
                            cur = c.Currency;
                            matchedCostKeys.Add(ck);
                        }

                        var costId = $"{runId}:cost";
                        costs[costId] = new AgentCost(costId, runId, null, tok.InTok, tok.OutTok, amt, cur);
                    }
                }
            }
        }

        // Any unmatched cost_report buckets still recorded as costs with null tokens (missing means unknown).
        foreach (var (ck, c) in costByDayModel)
        {
            if (matchedCostKeys.Contains(ck)) continue;
            var parts = ck.Split(':', 2);
            var dayKey = parts[0];
            var model = parts.Length > 1 ? parts[1] : "all";
            var runId = $"anthropic:cost:{dayKey}:{model}";
            var dayUtc = TryParseUtc(dayKey + "T00:00:00Z");
            runs.TryAdd(runId, new AgentRun(runId, "Claude API", "anthropic-admin-api", $"cost-{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc?.AddDays(1).AddSeconds(-1)));
            var costId = $"{runId}:cost";
            costs[costId] = new AgentCost(costId, runId, null, null, null, c.Amount, c.Currency);
        }

        notes.Add("Anthropic Admin API provides daily aggregates only; no prompts, code or work-item links are exposed or stored.");
        var document = new AgentActivityDocument(
            1,
            "Anthropic Admin API",
            asOfUtc,
            [],
            runs.Values.ToList(),
            interactions.Values.ToList(),
            costs.Values.ToList(),
            [],
            [],
            interactions.Count > 0,
            costs.Count > 0,
            notes);

        var summary = $"Synced {runs.Count} Anthropic daily runs, {interactions.Count} tool-action records and {costs.Count} cost records.";
        return new AgentActivityVendorFetchResult(document, summary, notes);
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

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? TryGetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static decimal? TryGetDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static DateTime? TryParseUtc(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : null;
}

/// <summary>
/// Cursor Team/Enterprise Admin API connector:
/// - POST https://api.cursor.com/teams/filtered-usage-events
/// Auth: HTTP Basic with API key as username and empty password.
/// </summary>
public sealed class CursorAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "Cursor";
    private static readonly Uri FilteredUsageEventsUri = new("https://api.cursor.com/teams/filtered-usage-events");

    public string ProviderId => AgentActivityProviders.Cursor;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        using var req = BuildPost(FilteredUsageEventsUri, apiKey, new { startDate = startMs, endDate = nowMs, page = 1, pageSize = 1 });
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode
            ? (true, "Verified against Cursor Admin API.")
            : (false, AgentActivityHttpHelpers.DescribeHttpFailure("Cursor", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var startMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var endMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var pages = new List<string>();
        const int maxPages = 10;

        for (var page = 1; page <= maxPages; page++)
        {
            using var req = BuildPost(FilteredUsageEventsUri, apiKey, new { startDate = startMs, endDate = endMs, page, pageSize = 200 });
            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("Cursor", resp.StatusCode));
            }

            var body = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
            pages.Add(body);

            using var doc = JsonDocument.Parse(body);
            var hasNext = doc.RootElement.TryGetProperty("pagination", out var pag)
                          && pag.ValueKind == JsonValueKind.Object
                          && pag.TryGetProperty("hasNextPage", out var hn)
                          && hn.ValueKind == JsonValueKind.True;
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
                var cloudAgentId = TryGetString(ev, "cloudAgentId");
                var conversationId = TryGetString(ev, "conversationId");
                var runKey = !string.IsNullOrWhiteSpace(cloudAgentId)
                    ? $"cursor:cloud:{cloudAgentId}"
                    : !string.IsNullOrWhiteSpace(conversationId)
                        ? $"cursor:conv:{conversationId}"
                        : $"cursor:event:{ts?.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) ?? idx.ToString(CultureInfo.InvariantCulture)}";

                var model = TryGetString(ev, "model");
                var kind = TryGetString(ev, "kind") ?? "usage_event";
                var projectId = TryGetString(ev, "projectId");
                var projectName = TryGetString(ev, "projectName");
                var repo = TryGetString(ev, "repo");
                var prNumber = ev.TryGetProperty("prNumber", out var prEl)
                    ? (prEl.ValueKind == JsonValueKind.Number ? prEl.GetRawText() : prEl.ValueKind == JsonValueKind.String ? prEl.GetString() : null)
                    : null;

                long? inTok = null;
                long? outTok = null;
                if (ev.TryGetProperty("tokenUsage", out var tu) && tu.ValueKind == JsonValueKind.Object)
                {
                    var inp = TryGetLong(tu, "inputTokens") ?? 0;
                    var cw = TryGetLong(tu, "cacheWriteTokens") ?? 0;
                    var cr = TryGetLong(tu, "cacheReadTokens") ?? 0;
                    var outp = TryGetLong(tu, "outputTokens") ?? 0;
                    if (tu.TryGetProperty("inputTokens", out _) || tu.TryGetProperty("cacheWriteTokens", out _) || tu.TryGetProperty("cacheReadTokens", out _))
                        inTok = inp + cw + cr;
                    if (tu.TryGetProperty("outputTokens", out _))
                        outTok = outp;
                }

                decimal? usd = null;
                if (TryGetDecimal(ev, "chargedCents") is decimal chargedCents)
                {
                    usd = Math.Round(chargedCents / 100m, 4, MidpointRounding.AwayFromZero);
                }

                if (!groupedRuns.TryGetValue(runKey, out var list))
                {
                    list = [];
                    groupedRuns[runKey] = list;
                }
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

            runs.Add(new AgentRun(
                runKey,
                "Cursor",
                "cursor-admin-api",
                runKey,
                "agent",
                "completed",
                workItemId,
                started,
                completed));

            long totalIn = 0;
            long totalOut = 0;
            var hasIn = false;
            var hasOut = false;
            decimal totalUsd = 0m;
            var hasUsd = false;

            for (var i = 0; i < ordered.Count; i++)
            {
                var ev = ordered[i];
                var kindLabel = string.IsNullOrWhiteSpace(ev.Model) ? ev.Kind : $"{ev.Kind} ({ev.Model})";
                interactions.Add(new AgentInteraction($"{runKey}:ev:{i + 1}", runKey, i + 1, kindLabel, ev.At));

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
                costs.Add(new AgentCost(
                    $"{runKey}:cost",
                    runKey,
                    workItemId,
                    hasIn ? totalIn : null,
                    hasOut ? totalOut : null,
                    hasUsd ? Math.Round(totalUsd, 4, MidpointRounding.AwayFromZero) : null,
                    hasUsd ? "USD" : null));
            }
        }

        var notes = new List<string>
        {
            "Cursor Admin API events are grouped by cloudAgentId or conversationId. User emails are discarded (agents are tools, not staff). Prompts and code are never exposed by this endpoint."
        };

        var docModel = new AgentActivityDocument(
            1,
            "Cursor Admin API",
            asOfUtc,
            workItems.Values.ToList(),
            runs,
            interactions,
            costs,
            artifacts.Values.ToList(),
            [],
            interactions.Count > 0,
            costs.Count > 0,
            notes);

        var summary = $"Synced {runs.Count} Cursor runs ({interactions.Count} usage events), {costs.Count} cost records and {artifacts.Count} PR artefacts.";
        return new AgentActivityVendorFetchResult(docModel, summary, notes);
    }

    private static HttpRequestMessage BuildPost(Uri uri, string apiKey, object payload)
    {
        OutboundEndpointPolicy.RequireAllowed(uri, ProviderPolicy);
        var req = new HttpRequestMessage(HttpMethod.Post, uri);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return req;
    }

    private static DateTime? ParseEpochMs(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return DateTimeOffset.FromUnixTimeMilliseconds(parsed).UtcDateTime;
        return null;
    }

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? TryGetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static decimal? TryGetDecimal(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}

/// <summary>
/// OpenAI Organization Usage and Costs Admin API connector:
/// - GET https://api.openai.com/v1/organization/usage/completions
/// - GET https://api.openai.com/v1/organization/costs
/// Auth: Bearer Admin API key (sk-admin-...).
/// </summary>
public sealed class OpenAiAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "OpenAI";

    public string ProviderId => AgentActivityProviders.OpenAi;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        var startUnix = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        var uri = new Uri($"https://api.openai.com/v1/organization/costs?start_time={startUnix}&limit=1");
        using var req = BuildGet(uri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode
            ? (true, "Verified against OpenAI Organization Admin API.")
            : (false, AgentActivityHttpHelpers.DescribeHttpFailure("OpenAI", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var startUnix = new DateTimeOffset(DateTime.SpecifyKind(fromUtc.Date, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var endUnix = new DateTimeOffset(DateTime.SpecifyKind(toUtc.Date.AddDays(1), DateTimeKind.Utc)).ToUnixTimeSeconds();

        var usageUri = new Uri($"https://api.openai.com/v1/organization/usage/completions?start_time={startUnix}&end_time={endUnix}&bucket_width=1d&group_by=model&group_by=project_id&limit=31");
        string? usageBody = null;
        using (var req = BuildGet(usageUri, apiKey))
        using (var resp = await http.SendAsync(req, cancellationToken))
        {
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("OpenAI Usage API", resp.StatusCode));
            }

            usageBody = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
        }

        var costsUri = new Uri($"https://api.openai.com/v1/organization/costs?start_time={startUnix}&end_time={endUnix}&bucket_width=1d&group_by=line_item&group_by=project_id&limit=31");
        string? costsBody = null;
        using (var req = BuildGet(costsUri, apiKey))
        using (var resp = await http.SendAsync(req, cancellationToken))
        {
            if (resp.IsSuccessStatusCode)
            {
                costsBody = await AgentActivityHttpHelpers.ReadBoundedAsync(resp, cancellationToken);
            }
        }

        return MapResponses(usageBody, costsBody, toUtc);
    }

    public static AgentActivityVendorFetchResult MapResponses(string? usagePayload, string? costsPayload, DateTime asOfUtc)
    {
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var interactions = new Dictionary<string, AgentInteraction>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);

        // Parse costs keyed by (day, project, model)
        var costLookup = new Dictionary<string, (decimal Amount, string Currency)>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(costsPayload))
        {
            using var doc = JsonDocument.Parse(costsPayload);
            if (doc.RootElement.TryGetProperty("data", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var startUnix = TryGetLong(bucket, "start_time");
                    var dayKey = startUnix is not null
                        ? DateTimeOffset.FromUnixTimeSeconds(startUnix.Value).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : asOfUtc.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        if (!r.TryGetProperty("amount", out var amtObj) || amtObj.ValueKind != JsonValueKind.Object) continue;
                        var val = TryGetDecimal(amtObj, "value");
                        if (val is null) continue;
                        var cur = (TryGetString(amtObj, "currency") ?? "USD").ToUpperInvariant();
                        var model = TryGetString(r, "model") ?? ExtractModelFromLineItem(TryGetString(r, "line_item")) ?? "all";
                        var project = TryGetString(r, "project_id") ?? "org";
                        var key = $"{dayKey}:{project}:{model}";
                        costLookup[key] = costLookup.TryGetValue(key, out var prev)
                            ? (prev.Amount + val.Value, cur)
                            : (val.Value, cur);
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
                    var startUnix = TryGetLong(bucket, "start_time");
                    var endUnix = TryGetLong(bucket, "end_time");
                    var started = startUnix is not null ? DateTimeOffset.FromUnixTimeSeconds(startUnix.Value).UtcDateTime : (DateTime?)null;
                    var ended = endUnix is not null ? DateTimeOffset.FromUnixTimeSeconds(endUnix.Value).UtcDateTime : (DateTime?)null;
                    var dayKey = (started?.Date ?? asOfUtc.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                    if (!bucket.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) continue;
                    foreach (var r in results.EnumerateArray())
                    {
                        var model = TryGetString(r, "model") ?? "unknown";
                        var project = TryGetString(r, "project_id") ?? "org";
                        var inTok = TryGetLong(r, "input_tokens");
                        var outTok = TryGetLong(r, "output_tokens");
                        var reqCount = TryGetLong(r, "num_model_requests");

                        var runId = $"openai:completions:{dayKey}:{project}:{model}";
                        runs[runId] = new AgentRun(
                            runId,
                            "OpenAI API",
                            "openai-admin-api",
                            $"completions-{dayKey}-{model}",
                            "agent",
                            "completed",
                            WorkItemExternalId: null,
                            StartedUtc: started,
                            CompletedUtc: ended);

                        if (reqCount is > 0)
                        {
                            var intId = $"{runId}:requests";
                            interactions[intId] = new AgentInteraction(intId, runId, 1, $"model_requests ({reqCount.Value})", started);
                        }

                        var ck = $"{dayKey}:{project}:{model}";
                        decimal? amt = null;
                        string? cur = null;
                        if (costLookup.TryGetValue(ck, out var c))
                        {
                            amt = Math.Round(c.Amount, 4, MidpointRounding.AwayFromZero);
                            cur = c.Currency;
                            matchedCosts.Add(ck);
                        }

                        var costId = $"{runId}:cost";
                        costs[costId] = new AgentCost(costId, runId, null, inTok, outTok, amt, cur);
                    }
                }
            }
        }

        // Record unmatched cost buckets with null tokens (missing means unknown).
        foreach (var (ck, c) in costLookup)
        {
            if (matchedCosts.Contains(ck)) continue;
            var parts = ck.Split(':');
            var dayKey = parts[0];
            var project = parts.Length > 1 ? parts[1] : "org";
            var model = parts.Length > 2 ? parts[2] : "all";
            var runId = $"openai:cost:{dayKey}:{project}:{model}";
            var dayUtc = DateTime.TryParse(dayKey, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
                ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
                : asOfUtc.Date;
            runs.TryAdd(runId, new AgentRun(runId, "OpenAI API", "openai-admin-api", $"cost-{dayKey}-{model}", "agent", "completed", null, dayUtc, dayUtc.AddDays(1).AddSeconds(-1)));
            var costId = $"{runId}:cost";
            costs[costId] = new AgentCost(costId, runId, null, null, null, Math.Round(c.Amount, 4, MidpointRounding.AwayFromZero), c.Currency);
        }

        var notes = new List<string>
        {
            "OpenAI Organization Admin API reports daily API usage and cost buckets only; consumer ChatGPT chats, prompts and work-item links are not exposed."
        };

        var document = new AgentActivityDocument(
            1,
            "OpenAI Organization API",
            asOfUtc,
            [],
            runs.Values.ToList(),
            interactions.Values.ToList(),
            costs.Values.ToList(),
            [],
            [],
            interactions.Count > 0,
            costs.Count > 0,
            notes);

        var summary = $"Synced {runs.Count} OpenAI daily usage buckets and {costs.Count} cost records.";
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

    private static string? ExtractModelFromLineItem(string? lineItem)
    {
        if (string.IsNullOrWhiteSpace(lineItem)) return null;
        var comma = lineItem.IndexOf(',');
        return comma > 0 ? lineItem[..comma].Trim() : lineItem.Trim();
    }

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? TryGetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static decimal? TryGetDecimal(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}

/// <summary>
/// DeepSeek API connector:
/// - GET https://api.deepseek.com/user/balance
/// DeepSeek does not expose a historical usage, token or per-run API.
/// This connector verifies credentials and records a balance snapshot without
/// fabricating runs or spend. Historical usage is imported from CSV.
/// </summary>
public sealed class DeepSeekAgentActivityClient(HttpClient http) : IAgentActivityVendorClient
{
    private const string ProviderPolicy = "DeepSeek";
    private static readonly Uri BalanceUri = new("https://api.deepseek.com/user/balance");

    public string ProviderId => AgentActivityProviders.DeepSeek;

    public async Task<(bool Ok, string Message)> VerifyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(BalanceUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        return resp.IsSuccessStatusCode
            ? (true, "Verified against DeepSeek /user/balance.")
            : (false, AgentActivityHttpHelpers.DescribeHttpFailure("DeepSeek", resp.StatusCode));
    }

    public async Task<AgentActivityVendorFetchResult> FetchAsync(string apiKey, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        using var req = BuildGet(BalanceUri, apiKey);
        using var resp = await http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(AgentActivityHttpHelpers.DescribeHttpFailure("DeepSeek", resp.StatusCode));
        }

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
                var cur = info.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "USD";
                var tot = info.TryGetProperty("total_balance", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "?";
                balances.Add($"{tot} {cur}");
            }
        }

        var balanceText = balances.Count > 0 ? string.Join(", ", balances) : "no balance entries returned";
        var summary = $"DeepSeek key verified (available: {(isAvailable ? "yes" : "no")}, balance: {balanceText}). No runs imported because DeepSeek exposes only current credit balance, not historical usage.";
        var notes = new List<string>
        {
            summary,
            "To import historical DeepSeek token usage and spend, export a billing CSV from the DeepSeek Platform console and upload it on the Import page."
        };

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
