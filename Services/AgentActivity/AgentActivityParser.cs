using System.Globalization;
using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

/// <summary>
/// Reads an agent activity export: the shape of scripts/agent-delivery-fixture.json
/// (workItems, runs with actorType human/agent, artifacts, decisions,
/// measurements), optionally extended with <c>interactions</c> and <c>costs</c>.
///
/// Only allow-listed fields are read. Anything else in the file — prompts,
/// transcripts, diffs, output text — is dropped here and never stored, and the
/// result says how many fields were dropped. The file's own tenantId is kept
/// as a label for the audit trail; the tenant is always the signed-in one.
///
/// Links are taken only as stated. A run with no workItemId stays unlinked;
/// nothing is matched by timing, names or tool.
/// </summary>
public static class AgentActivityParser
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxRecordsPerList = 20_000;

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["$"] = ["schemaVersion", "tenantId", "asOfUtc", "workItems", "runs", "artifacts", "decisions", "measurements", "interactions", "costs", "expectations"],
        ["workItems"] = ["id", "tenantId", "source", "connectionId", "externalId", "title"],
        ["runs"] = ["id", "tenantId", "source", "connectionId", "externalId", "workItemId", "actorType", "status", "startedUtc", "completedUtc", "model"],
        ["artifacts"] = ["id", "tenantId", "runId", "kind", "url", "reference"],
        ["decisions"] = ["id", "tenantId", "artifactId", "kind", "status", "decidedUtc"],
        ["interactions"] = ["id", "tenantId", "runId", "sequence", "kind", "occurredUtc"],
        ["costs"] = ["id", "tenantId", "runId", "workItemId", "inputTokens", "outputTokens", "amount", "currency"],
    };

    public static AgentActivityParseResult Parse(string json)
    {
        var errors = new List<string>();
        var notes = new List<string>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return new AgentActivityParseResult(null, ["The file isn't valid JSON."]);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AgentActivityParseResult(null, ["The file must be a JSON object with a \"runs\" list."]);
            }

            var dropped = 0;
            dropped += CountDropped(root, "$");

            var version = 1;
            if (root.TryGetProperty("schemaVersion", out var v))
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out version))
                {
                    errors.Add("schemaVersion must be a whole number.");
                }
                else if (version != SupportedSchemaVersion)
                {
                    errors.Add($"schemaVersion {version} isn't supported. This proof of concept reads version {SupportedSchemaVersion}.");
                }
            }

            if (!root.TryGetProperty("runs", out var runsEl) || runsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add("The file has no \"runs\" list.");
            }

            var workItems = new List<AgentWorkItem>();
            foreach (var (e, i) in Items(root, "workItems", errors, ref dropped))
            {
                var id = RequiredId(e, "workItems", i, errors);
                if (id is null) continue;
                workItems.Add(new AgentWorkItem(id, Str(e, "source", 64), Str(e, "externalId", 128), Str(e, "title", 256)));
            }

            var runs = new List<AgentRun>();
            foreach (var (e, i) in Items(root, "runs", errors, ref dropped))
            {
                var id = RequiredId(e, "runs", i, errors);
                if (id is null) continue;
                var actor = Str(e, "actorType", 16)?.ToLowerInvariant();
                if (actor is not ("agent" or "human"))
                {
                    errors.Add($"runs[{i}] ({id}): actorType must be \"agent\" or \"human\".");
                    continue;
                }

                var tool = Str(e, "source", 64) ?? (actor == "human" ? "human" : null);
                if (tool is null)
                {
                    errors.Add($"runs[{i}] ({id}): an agent run needs a \"source\" naming the tool.");
                    continue;
                }

                runs.Add(new AgentRun(id, tool, Str(e, "connectionId", 128), Str(e, "externalId", 128), actor,
                    Str(e, "status", 32)?.ToLowerInvariant(), Str(e, "workItemId", 128),
                    Date(e, "startedUtc", $"runs[{i}]", errors), Date(e, "completedUtc", $"runs[{i}]", errors)));
            }

            var artifacts = new List<AgentArtifact>();
            foreach (var (e, i) in Items(root, "artifacts", errors, ref dropped))
            {
                var id = RequiredId(e, "artifacts", i, errors);
                if (id is null) continue;
                artifacts.Add(new AgentArtifact(id, Str(e, "runId", 128), Str(e, "kind", 32), Str(e, "url", 512) ?? Str(e, "reference", 512)));
            }

            var decisions = new List<AgentDecision>();
            foreach (var (e, i) in Items(root, "decisions", errors, ref dropped))
            {
                var id = RequiredId(e, "decisions", i, errors);
                if (id is null) continue;
                decisions.Add(new AgentDecision(id, Str(e, "artifactId", 128), Str(e, "kind", 32)?.ToLowerInvariant(),
                    Str(e, "status", 32)?.ToLowerInvariant(), Date(e, "decidedUtc", $"decisions[{i}]", errors)));
            }

            var hasInteractions = root.TryGetProperty("interactions", out var interEl) && interEl.ValueKind == JsonValueKind.Array;
            var interactions = new List<AgentInteraction>();
            foreach (var (e, i) in Items(root, "interactions", errors, ref dropped))
            {
                var id = RequiredId(e, "interactions", i, errors);
                if (id is null) continue;
                var runId = Str(e, "runId", 128);
                if (runId is null)
                {
                    errors.Add($"interactions[{i}] ({id}): runId is required.");
                    continue;
                }

                int? seq = null;
                if (e.TryGetProperty("sequence", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var sv)) seq = sv;
                interactions.Add(new AgentInteraction(id, runId, seq, Str(e, "kind", 32)?.ToLowerInvariant(),
                    Date(e, "occurredUtc", $"interactions[{i}]", errors)));
            }

            var hasCosts = root.TryGetProperty("costs", out var costsEl) && costsEl.ValueKind == JsonValueKind.Array;
            var costs = new List<AgentCost>();
            foreach (var (e, i) in Items(root, "costs", errors, ref dropped))
            {
                var id = RequiredId(e, "costs", i, errors);
                if (id is null) continue;
                var amount = Dec(e, "amount", $"costs[{i}]", errors);
                var currency = Str(e, "currency", 8)?.ToUpperInvariant();
                if (amount is not null && currency is null)
                {
                    errors.Add($"costs[{i}] ({id}): an amount needs a currency.");
                    continue;
                }

                costs.Add(new AgentCost(id, Str(e, "runId", 128), Str(e, "workItemId", 128),
                    Long(e, "inputTokens", $"costs[{i}]", errors), Long(e, "outputTokens", $"costs[{i}]", errors), amount, currency));
            }

            Duplicates("workItems", workItems.Select(w => w.ExternalId), errors);
            Duplicates("runs", runs.Select(x => x.ExternalId), errors);
            Duplicates("artifacts", artifacts.Select(x => x.ExternalId), errors);
            Duplicates("decisions", decisions.Select(x => x.ExternalId), errors);
            Duplicates("interactions", interactions.Select(x => x.ExternalId), errors);
            Duplicates("costs", costs.Select(x => x.ExternalId), errors);

            if (dropped > 0)
            {
                notes.Add($"{dropped} field{(dropped == 1 ? " was" : "s were")} not on the allowed list (for example prompt, transcript or output text) and {(dropped == 1 ? "was" : "were")} not stored.");
            }

            if (!hasInteractions) notes.Add("The file has no interactions list, so interaction counts are shown as unknown.");
            if (!hasCosts) notes.Add("The file has no costs list, so costs are shown as unknown.");

            if (errors.Count > 0)
            {
                return new AgentActivityParseResult(null, errors);
            }

            var document = new AgentActivityDocument(version, Str(root, "tenantId", 128), Date(root, "asOfUtc", "file", errors),
                workItems, runs, interactions, costs, artifacts, decisions, hasInteractions, hasCosts, notes);
            return errors.Count > 0 ? new AgentActivityParseResult(null, errors) : new AgentActivityParseResult(document, []);
        }
    }

    /// <summary>The allow-listed document, as stored in Bronze and offered as the demo download.</summary>
    public static string ToAllowListedJson(AgentActivityDocument d) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = d.SchemaVersion,
            tenantId = d.SourceTenantLabel,
            asOfUtc = d.AsOfUtc,
            workItems = d.WorkItems.Select(w => new { id = w.ExternalId, source = w.Source, externalId = w.SourceExternalId, title = w.Title }),
            runs = d.Runs.Select(r => new
            {
                id = r.ExternalId, source = r.Tool, connectionId = r.ConnectionId, externalId = r.SourceExternalId,
                workItemId = r.WorkItemExternalId, actorType = r.ActorType, status = r.Status, startedUtc = r.StartedUtc, completedUtc = r.CompletedUtc
            }),
            artifacts = d.Artifacts.Select(a => new { id = a.ExternalId, runId = a.RunExternalId, kind = a.Kind, url = a.Reference }),
            decisions = d.Decisions.Select(x => new { id = x.ExternalId, artifactId = x.ArtifactExternalId, kind = x.Kind, status = x.Status, decidedUtc = x.DecidedUtc }),
            interactions = d.HasInteractions ? d.Interactions.Select(x => new { id = x.ExternalId, runId = x.RunExternalId, sequence = x.Sequence, kind = x.Kind, occurredUtc = x.OccurredUtc }) : null,
            costs = d.HasCosts ? d.Costs.Select(c => new { id = c.ExternalId, runId = c.RunExternalId, workItemId = c.WorkItemExternalId, inputTokens = c.InputTokens, outputTokens = c.OutputTokens, cachedTokens = c.CachedTokens, amount = c.Amount, currency = c.Currency, workspace = c.Workspace, source = c.Source }) : null
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, WriteIndented = true });

    private static IEnumerable<(JsonElement, int)> Items(JsonElement root, string name, List<string> errors, ref int dropped)
    {
        var list = new List<(JsonElement, int)>();
        if (!root.TryGetProperty(name, out var arr) || arr.ValueKind == JsonValueKind.Null) return list;
        if (arr.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"\"{name}\" must be a list.");
            return list;
        }

        if (arr.GetArrayLength() > MaxRecordsPerList)
        {
            errors.Add($"\"{name}\" has more than {MaxRecordsPerList} records. Split the file.");
            return list;
        }

        var i = 0;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{name}[{i}] isn't an object.");
            }
            else
            {
                dropped += CountDropped(e, name);
                list.Add((e, i));
            }

            i++;
        }

        return list;
    }

    private static int CountDropped(JsonElement obj, string list) =>
        obj.EnumerateObject().Count(p => !Allowed[list].Contains(p.Name, StringComparer.Ordinal));

    private static string? RequiredId(JsonElement e, string list, int i, List<string> errors)
    {
        var id = Str(e, "id", 128);
        if (id is null) errors.Add($"{list}[{i}] has no id.");
        return id;
    }

    private static string? Str(JsonElement e, string name, int max)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        string? s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static DateTime? Date(JsonElement e, string name, string where, List<string> errors)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.UtcDateTime;
        }

        errors.Add($"{where}: {name} isn't a date and time.");
        return null;
    }

    private static long? Long(JsonElement e, string name, string where, List<string> errors)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0) return n;
        errors.Add($"{where}: {name} must be a whole number of zero or more.");
        return null;
    }

    private static decimal? Dec(JsonElement e, string name, string where, List<string> errors)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) && n >= 0) return n;
        errors.Add($"{where}: {name} must be a number of zero or more.");
        return null;
    }

    private static void Duplicates(string list, IEnumerable<string> ids, List<string> errors)
    {
        foreach (var dup in ids.GroupBy(x => x, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            errors.Add($"{list}: id \"{dup}\" appears more than once.");
        }
    }
}
