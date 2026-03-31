using System.Text;
using System.Text.RegularExpressions;

public sealed class MarkdownMemoryStore
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "that", "this", "with", "from", "have", "what", "when", "where", "would",
        "could", "should", "into", "about", "your", "ours", "them", "they", "then", "than",
        "want", "need", "just", "like", "will", "type", "quit", "show", "user", "assistant",
        "det", "att", "som", "for", "med", "och", "har", "kan", "den", "detta", "fran"
    };

    private readonly string _rootPath;
    private readonly string _shortPath;
    private readonly string _longPath;

    public MarkdownMemoryStore(string rootPath, int shortMemoryLimit = 12)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("A root path is required.", nameof(rootPath));
        }

        if (shortMemoryLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(shortMemoryLimit), "Short memory limit must be at least 1.");
        }

        _rootPath = rootPath;
        _shortPath = Path.Combine(rootPath, "short");
        _longPath = Path.Combine(rootPath, "long");
        ShortMemoryLimit = shortMemoryLimit;
    }

    public int ShortMemoryLimit { get; }

    public async Task EnsureInitializedAsync()
    {
        Directory.CreateDirectory(_rootPath);
        Directory.CreateDirectory(_shortPath);
        Directory.CreateDirectory(_longPath);

        await EnsureFileAsync(Path.Combine(_shortPath, "RULES.md"), BuildShortRules());
        await EnsureFileAsync(Path.Combine(_longPath, "RULES.md"), BuildLongRules());
        await RebuildRegisterAsync();
    }

    public async Task<StoredMemory> RememberTurnAsync(string prompt, string assistantResponse, string model, string sessionId)
    {
        await EnsureInitializedAsync();

        var entry = CreateShortMemory(prompt, assistantResponse, model, sessionId);
        entry = await WriteNewEntryAsync(_shortPath, entry);

        await EnforceShortLimitAsync();
        return entry;
    }

    public async Task<IReadOnlyList<MemorySearchHit>> SearchAsync(string query, int maxResults = 5)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var shortMemories = await LoadEntriesAsync(_shortPath);
        var longMemories = await LoadEntriesAsync(_longPath);

        return shortMemories
            .Concat(longMemories)
            .Select(entry => new { Entry = entry, Score = Score(entry, query) })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Entry.LastRecalledAt ?? candidate.Entry.ArchivedAt ?? candidate.Entry.CreatedAt)
            .Take(maxResults)
            .Select(candidate => new MemorySearchHit(
                candidate.Entry.Id,
                candidate.Entry.Title,
                candidate.Entry.Summary,
                candidate.Entry.Tags,
                candidate.Entry.Layer))
            .ToArray();
    }

    public async Task<StoredMemory?> GetByIdAsync(string memoryId)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(memoryId))
        {
            return null;
        }

        var shortMemories = await LoadEntriesAsync(_shortPath);
        var longMemories = await LoadEntriesAsync(_longPath);

        return shortMemories
            .Concat(longMemories)
            .FirstOrDefault(entry => string.Equals(entry.Id, memoryId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<StoredMemory> WriteNoteAsync(string title, string summary, string details, string? tags, string model, string sessionId)
    {
        await EnsureInitializedAsync();

        var entry = CreateDurableNote(title, summary, details, tags, model, sessionId);
        entry = await WriteNewEntryAsync(_shortPath, entry);

        await EnforceShortLimitAsync();
        return entry;
    }

    public async Task<MemoryForgetResult> ForgetAsync(string memoryIdOrQuery)
    {
        await EnsureInitializedAsync();

        var lookup = memoryIdOrQuery?.Trim() ?? string.Empty;
        if (lookup.Length == 0)
        {
            return new MemoryForgetResult(false, string.Empty, null, [], false);
        }

        var shortMemories = await LoadEntriesAsync(_shortPath);
        var longMemories = await LoadEntriesAsync(_longPath);
        var allMemories = shortMemories.Concat(longMemories).ToArray();

        var target = allMemories.FirstOrDefault(entry => string.Equals(entry.Id, lookup, StringComparison.OrdinalIgnoreCase));
        target ??= allMemories
            .Select(entry => new { Entry = entry, Score = Score(entry, lookup) })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Entry.LastRecalledAt ?? candidate.Entry.ArchivedAt ?? candidate.Entry.CreatedAt)
            .Select(candidate => candidate.Entry)
            .FirstOrDefault();

        if (target is null)
        {
            return new MemoryForgetResult(false, lookup, null, [], false);
        }

        var relatedLongId = target.Layer == MemoryLayer.Long
            ? target.Id
            : target.SourceLongId;

        var toRemove = allMemories
            .Where(entry =>
                string.Equals(entry.Id, target.Id, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(relatedLongId) &&
                 (string.Equals(entry.Id, relatedLongId, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(entry.SourceLongId, relatedLongId, StringComparison.OrdinalIgnoreCase))))
            .GroupBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        foreach (var entry in toRemove)
        {
            if (File.Exists(entry.FilePath))
            {
                File.Delete(entry.FilePath);
            }
        }

        await RebuildRegisterAsync();

        return new MemoryForgetResult(
            true,
            lookup,
            target.Title,
            toRemove.Select(entry => entry.Id).ToArray(),
            toRemove.Any(entry => entry.Layer == MemoryLayer.Short));
    }

    public async Task<string> BuildShortMemoryContextAsync()
    {
        await EnsureInitializedAsync();

        var shortMemories = await LoadEntriesAsync(_shortPath);
        if (shortMemories.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("Markdown memory loaded for this session.");
        builder.AppendLine($"Short-term memory ({shortMemories.Count}/{ShortMemoryLimit}, exact-first):");
        builder.AppendLine();

        for (var index = 0; index < shortMemories.Count; index++)
        {
            var entry = shortMemories[index];
            builder.AppendLine($"### {index + 1}. {entry.Title}");
            builder.AppendLine(entry.BodyMarkdown.Trim());
            builder.AppendLine();
        }

        builder.AppendLine("Long-term memory references are indexed in memory/long/REGISTER.md and can be recalled when needed.");
        return builder.ToString().Trim();
    }

    public async Task<StoredMemory?> RecallAsync(string query)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var longMemories = await LoadEntriesAsync(_longPath);
        var bestMatch = longMemories
            .Select(entry => new { Entry = entry, Score = Score(entry, query) })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Entry.LastRecalledAt ?? candidate.Entry.ArchivedAt ?? candidate.Entry.CreatedAt)
            .Select(candidate => candidate.Entry)
            .FirstOrDefault();

        if (bestMatch is null)
        {
            return null;
        }

        var updatedLong = bestMatch with
        {
            RecallCount = bestMatch.RecallCount + 1,
            LastRecalledAt = DateTimeOffset.UtcNow,
            BodyMarkdown = AppendRecallNote(bestMatch.BodyMarkdown, query),
        };
        await WriteExistingEntryAsync(updatedLong);

        var recalled = CreateRecalledShortMemory(updatedLong, query);
        recalled = await WriteNewEntryAsync(_shortPath, recalled);

        await EnforceShortLimitAsync();
        await RebuildRegisterAsync();

        return recalled;
    }

    public async Task<MemoryStatus> GetStatusAsync()
    {
        await EnsureInitializedAsync();

        var shortMemories = await LoadEntriesAsync(_shortPath);
        var longMemories = await LoadEntriesAsync(_longPath);

        return new MemoryStatus(
            ShortMemoryLimit,
            shortMemories.Count,
            longMemories.Count,
            shortMemories.Select(entry => entry.Title).ToArray(),
            longMemories.Select(entry => entry.Title).ToArray());
    }

    public async Task<string> BuildStatusTextAsync()
    {
        var status = await GetStatusAsync();
        var builder = new StringBuilder();

        builder.AppendLine($"Short-term memory: {status.ShortCount}/{status.ShortLimit}");
        if (status.ShortTitles.Count == 0)
        {
            builder.AppendLine("- No active short-term memories.");
        }
        else
        {
            foreach (var title in status.ShortTitles)
            {
                builder.AppendLine($"- {title}");
            }
        }

        builder.AppendLine();
        builder.AppendLine($"Long-term memory references: {status.LongCount}");
        if (status.LongTitles.Count == 0)
        {
            builder.AppendLine("- No archived long-term references.");
        }
        else
        {
            foreach (var title in status.LongTitles.Take(5))
            {
                builder.AppendLine($"- {title}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("Register: memory/long/REGISTER.md");
        builder.AppendLine("Use '/memory recall <query>' to pull a long-term reference back into short-term memory.");
        return builder.ToString().Trim();
    }

    private async Task EnforceShortLimitAsync()
    {
        var shortMemories = await LoadEntriesAsync(_shortPath);

        while (shortMemories.Count > ShortMemoryLimit)
        {
            var oldest = shortMemories[0];
            var archived = CreateLongReference(oldest);
            archived = await WriteNewEntryAsync(_longPath, archived);

            if (File.Exists(oldest.FilePath))
            {
                File.Delete(oldest.FilePath);
            }

            shortMemories.RemoveAt(0);
        }

        await RebuildRegisterAsync();
    }

    private async Task<List<StoredMemory>> LoadEntriesAsync(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return [];
        }

        var entries = new List<StoredMemory>();

        foreach (var filePath in Directory.GetFiles(folderPath, "*.md"))
        {
            var fileName = Path.GetFileName(filePath);
            if (string.Equals(fileName, "RULES.md", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "REGISTER.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entries.Add(await ReadEntryAsync(filePath));
        }

        entries.Sort((left, right) => left.CreatedAt.CompareTo(right.CreatedAt));
        return entries;
    }

    private async Task<StoredMemory> ReadEntryAsync(string filePath)
    {
        var text = await File.ReadAllTextAsync(filePath);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        if (lines.Length < 3 || lines[0] != "---")
        {
            throw new InvalidDataException($"Memory file '{filePath}' does not have valid metadata.");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 1;
        for (; index < lines.Length; index++)
        {
            if (lines[index] == "---")
            {
                index++;
                break;
            }

            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                continue;
            }

            var separatorIndex = lines[index].IndexOf(':');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = lines[index][..separatorIndex].Trim();
            var value = lines[index][(separatorIndex + 1)..].Trim();
            metadata[key] = value;
        }

        var body = string.Join(Environment.NewLine, lines[index..]).Trim();
        return new StoredMemory(
            Id: GetRequired(metadata, "id"),
            Title: GetRequired(metadata, "title"),
            Summary: GetRequired(metadata, "summary"),
            Tags: ParseTags(GetOptional(metadata, "tags")),
            CreatedAt: DateTimeOffset.Parse(GetRequired(metadata, "createdAt")),
            Model: GetOptional(metadata, "model") ?? string.Empty,
            SessionId: GetOptional(metadata, "sessionId") ?? string.Empty,
            ExactPrompt: GetOptional(metadata, "exactPrompt"),
            ExactAssistantResponse: GetOptional(metadata, "exactAssistantResponse"),
            ArchivedAt: ParseNullableDate(GetOptional(metadata, "archivedAt")),
            RecallCount: int.TryParse(GetOptional(metadata, "recallCount"), out var recallCount) ? recallCount : 0,
            LastRecalledAt: ParseNullableDate(GetOptional(metadata, "lastRecalledAt")),
            SourceLongId: GetOptional(metadata, "sourceLongId"),
            Layer: Enum.TryParse<MemoryLayer>(GetOptional(metadata, "layer"), ignoreCase: true, out var layer) ? layer : MemoryLayer.Short,
            FilePath: filePath,
            BodyMarkdown: body);
    }

    private async Task<StoredMemory> WriteNewEntryAsync(string folderPath, StoredMemory entry)
    {
        var filePath = BuildEntryPath(folderPath, entry);
        var persisted = entry with { FilePath = filePath };
        await WriteExistingEntryAsync(persisted);
        return persisted;
    }

    private static async Task WriteExistingEntryAsync(StoredMemory entry)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"id: {entry.Id}");
        builder.AppendLine($"layer: {entry.Layer}");
        builder.AppendLine($"title: {ToMetadataValue(entry.Title)}");
        builder.AppendLine($"summary: {ToMetadataValue(entry.Summary)}");
        builder.AppendLine($"createdAt: {entry.CreatedAt:O}");
        builder.AppendLine($"model: {ToMetadataValue(entry.Model)}");
        builder.AppendLine($"sessionId: {ToMetadataValue(entry.SessionId)}");
        builder.AppendLine($"tags: {string.Join(",", entry.Tags)}");
        builder.AppendLine($"exactPrompt: {ToMetadataValue(entry.ExactPrompt)}");
        builder.AppendLine($"exactAssistantResponse: {ToMetadataValue(entry.ExactAssistantResponse)}");
        builder.AppendLine($"archivedAt: {FormatNullableDate(entry.ArchivedAt)}");
        builder.AppendLine($"recallCount: {entry.RecallCount}");
        builder.AppendLine($"lastRecalledAt: {FormatNullableDate(entry.LastRecalledAt)}");
        builder.AppendLine($"sourceLongId: {ToMetadataValue(entry.SourceLongId)}");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine(entry.BodyMarkdown.Trim());
        builder.AppendLine();

        await File.WriteAllTextAsync(entry.FilePath, builder.ToString());
    }

    private async Task RebuildRegisterAsync()
    {
        Directory.CreateDirectory(_longPath);
        var longMemories = await LoadEntriesAsync(_longPath);
        var registerPath = Path.Combine(_longPath, "REGISTER.md");

        var builder = new StringBuilder();
        builder.AppendLine("# Long-Term Memory Register");
        builder.AppendLine();
        builder.AppendLine("This file maps archived memory references and the tags you can use to recall them.");
        builder.AppendLine();

        if (longMemories.Count == 0)
        {
            builder.AppendLine("_No long-term memories yet._");
        }
        else
        {
            builder.AppendLine("| File | Title | Tags | Archived | Recalls | Summary |");
            builder.AppendLine("| --- | --- | --- | --- | --- | --- |");

            foreach (var entry in longMemories.OrderByDescending(memory => memory.ArchivedAt ?? memory.CreatedAt))
            {
                var archivedAt = entry.ArchivedAt?.UtcDateTime.ToString("yyyy-MM-dd") ?? entry.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd");
                builder.AppendLine($"| {EscapeTableCell(Path.GetFileName(entry.FilePath))} | {EscapeTableCell(entry.Title)} | {EscapeTableCell(string.Join(", ", entry.Tags))} | {archivedAt} | {entry.RecallCount} | {EscapeTableCell(entry.Summary)} |");
            }
        }

        await File.WriteAllTextAsync(registerPath, builder.ToString());
    }

    private StoredMemory CreateShortMemory(string prompt, string assistantResponse, string model, string sessionId)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var title = CreateTitle(prompt);
        var summary = CreateSummary(prompt, assistantResponse);
        var tags = CreateTags(prompt, assistantResponse);
        var body = string.Join(Environment.NewLine, [
            $"# {title}",
            string.Empty,
            "## Summary",
            summary,
            string.Empty,
            "## Exact User Prompt",
            prompt.Trim(),
            string.Empty,
            "## Exact Assistant Response",
            assistantResponse.Trim(),
        ]);

        return new StoredMemory(
            Id: CreateId(title),
            Title: title,
            Summary: summary,
            Tags: tags,
            CreatedAt: createdAt,
            Model: model,
            SessionId: sessionId,
            ExactPrompt: prompt.Trim(),
            ExactAssistantResponse: assistantResponse.Trim(),
            ArchivedAt: null,
            RecallCount: 0,
            LastRecalledAt: null,
            SourceLongId: null,
            Layer: MemoryLayer.Short,
            FilePath: string.Empty,
            BodyMarkdown: body);
    }

    private StoredMemory CreateLongReference(StoredMemory shortEntry)
    {
        var archivedAt = DateTimeOffset.UtcNow;
        var body = string.Join(Environment.NewLine, [
            $"# {shortEntry.Title}",
            string.Empty,
            "## Summary",
            shortEntry.Summary,
            string.Empty,
            "## Retrieval Reference",
            $"Archived from short-term memory after exceeding the short-term limit of {ShortMemoryLimit}.",
            $"Original tags: {string.Join(", ", shortEntry.Tags)}",
        ]);

        return shortEntry with
        {
            Layer = MemoryLayer.Long,
            ArchivedAt = archivedAt,
            ExactPrompt = null,
            ExactAssistantResponse = null,
            RecallCount = 0,
            LastRecalledAt = null,
            FilePath = string.Empty,
            BodyMarkdown = body,
        };
    }

    private StoredMemory CreateDurableNote(string title, string summary, string details, string? tags, string model, string sessionId)
    {
        var normalizedTitle = CreateTitle(title);
        var normalizedSummary = string.IsNullOrWhiteSpace(summary)
            ? Truncate(Regex.Replace(details.Trim(), "\\s+", " "), 120)
            : Regex.Replace(summary.Trim(), "\\s+", " ");
        var normalizedDetails = string.IsNullOrWhiteSpace(details)
            ? normalizedSummary
            : details.Trim();
        var parsedTags = ParseExplicitTags(tags, normalizedTitle, normalizedSummary, normalizedDetails);

        var body = string.Join(Environment.NewLine, [
            $"# {normalizedTitle}",
            string.Empty,
            "## Summary",
            normalizedSummary,
            string.Empty,
            "## Durable Note",
            normalizedDetails,
        ]);

        return new StoredMemory(
            Id: CreateId(normalizedTitle),
            Title: normalizedTitle,
            Summary: normalizedSummary,
            Tags: parsedTags,
            CreatedAt: DateTimeOffset.UtcNow,
            Model: model,
            SessionId: sessionId,
            ExactPrompt: null,
            ExactAssistantResponse: null,
            ArchivedAt: null,
            RecallCount: 0,
            LastRecalledAt: null,
            SourceLongId: null,
            Layer: MemoryLayer.Short,
            FilePath: string.Empty,
            BodyMarkdown: body);
    }

    private StoredMemory CreateRecalledShortMemory(StoredMemory longEntry, string query)
    {
        var body = string.Join(Environment.NewLine, [
            $"# {longEntry.Title}",
            string.Empty,
            "## Summary",
            longEntry.Summary,
            string.Empty,
            "## Recalled From Long-Term Memory",
            $"Query: {query.Trim()}",
            $"Tags: {string.Join(", ", longEntry.Tags)}",
            $"Source memory id: {longEntry.Id}",
        ]);

        return new StoredMemory(
            Id: CreateId(longEntry.Title),
            Title: longEntry.Title,
            Summary: $"Recalled long-term reference for {longEntry.Title}.",
            Tags: longEntry.Tags,
            CreatedAt: DateTimeOffset.UtcNow,
            Model: longEntry.Model,
            SessionId: longEntry.SessionId,
            ExactPrompt: null,
            ExactAssistantResponse: null,
            ArchivedAt: null,
            RecallCount: 0,
            LastRecalledAt: null,
            SourceLongId: longEntry.Id,
            Layer: MemoryLayer.Short,
            FilePath: string.Empty,
            BodyMarkdown: body);
    }

    private static int Score(StoredMemory entry, string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return 0;
        }

        var score = 0;
        foreach (var term in terms)
        {
            if (entry.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
            }

            if (entry.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                score += 4;
            }

            if (entry.Summary.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }
        }

        return score;
    }

    private string BuildEntryPath(string folderPath, StoredMemory entry)
    {
        var fileName = $"{entry.Id}-{Slugify(entry.Title)}.md";
        return Path.Combine(folderPath, fileName);
    }

    private static string CreateId(string title)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var suffix = Guid.NewGuid().ToString("N")[..6];
        return $"{timestamp}-{suffix}";
    }

    private static string CreateTitle(string prompt)
    {
        var normalized = Regex.Replace(prompt.Trim(), "\\s+", " ");
        if (normalized.Length <= 60)
        {
            return normalized;
        }

        return normalized[..57].TrimEnd() + "...";
    }

    private static string CreateSummary(string prompt, string assistantResponse)
    {
        var promptPart = Regex.Replace(prompt.Trim(), "\\s+", " ");
        var responsePart = Regex.Replace(assistantResponse.Trim(), "\\s+", " ");
        var summary = $"Prompt: {Truncate(promptPart, 80)} Response: {Truncate(responsePart, 120)}";
        return summary;
    }

    private static IReadOnlyList<string> CreateTags(string prompt, string assistantResponse)
    {
        var combined = $"{prompt} {assistantResponse}";
        var matches = Regex.Matches(combined, "[\\p{L}\\p{Nd}][\\p{L}\\p{Nd}_-]*");
        var tags = new List<string>();

        foreach (Match match in matches)
        {
            var value = match.Value.ToLowerInvariant();
            if (value.Length < 4 || StopWords.Contains(value) || tags.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            tags.Add(value);
            if (tags.Count == 5)
            {
                break;
            }
        }

        if (tags.Count == 0)
        {
            tags.Add("general");
        }

        return tags;
    }

    private static IReadOnlyList<string> ParseExplicitTags(string? tags, string title, string summary, string details)
    {
        if (!string.IsNullOrWhiteSpace(tags))
        {
            var explicitTags = tags
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(tag => tag.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (explicitTags.Length > 0)
            {
                return explicitTags;
            }
        }

        return CreateTags($"{title} {summary}", details);
    }

    private string BuildShortRules()
    {
        return string.Join(Environment.NewLine, [
            "# Short-Term Memory Rules",
            string.Empty,
            "- Short-term memory is stored as exact-first markdown notes.",
            $"- Keep at most {ShortMemoryLimit} active short-term memories.",
            "- When the limit is exceeded, the oldest short-term memory is archived into long-term memory.",
            "- Short-term memory is injected at session start so the assistant does not start from scratch.",
        ]);
    }

    private static string BuildLongRules()
    {
        return string.Join(Environment.NewLine, [
            "# Long-Term Memory Rules",
            string.Empty,
            "- Long-term memory stores compact references instead of full exact turn history.",
            "- Every archived memory must be listed in REGISTER.md with tags and a short summary.",
            "- Recalled long-term memories should update their recall metadata so future retrieval is easier to audit.",
        ]);
    }

    private static async Task EnsureFileAsync(string path, string content)
    {
        if (!File.Exists(path))
        {
            await File.WriteAllTextAsync(path, content + Environment.NewLine);
        }
    }

    private static string ToMetadataValue(string? value)
    {
        return value is null ? string.Empty : Regex.Replace(value.Trim(), "\\s+", " ");
    }

    private static string FormatNullableDate(DateTimeOffset? value)
    {
        return value?.ToString("O") ?? string.Empty;
    }

    private static DateTimeOffset? ParseNullableDate(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : DateTimeOffset.Parse(value);
    }

    private static string GetRequired(Dictionary<string, string> metadata, string key)
    {
        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidDataException($"Missing required metadata field '{key}'.");
    }

    private static string? GetOptional(Dictionary<string, string> metadata, string key)
    {
        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    private static IReadOnlyList<string> ParseTags(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..(maxLength - 3)].TrimEnd() + "...";
    }

    private static string Slugify(string value)
    {
        var slug = Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0)
        {
            slug = "memory";
        }

        return slug.Length <= 40 ? slug : slug[..40].Trim('-');
    }

    private static string EscapeTableCell(string value)
    {
        return value.Replace("|", "/", StringComparison.Ordinal).Replace(Environment.NewLine, " ", StringComparison.Ordinal);
    }

    private static string AppendRecallNote(string bodyMarkdown, string query)
    {
        return string.Join(Environment.NewLine, [
            bodyMarkdown.TrimEnd(),
            string.Empty,
            "## Recall Log",
            $"- {DateTimeOffset.UtcNow:O}: Recalled with query '{query.Trim()}'.",
        ]);
    }
}

public enum MemoryLayer
{
    Short,
    Long,
}

public sealed record StoredMemory(
    string Id,
    string Title,
    string Summary,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAt,
    string Model,
    string SessionId,
    string? ExactPrompt,
    string? ExactAssistantResponse,
    DateTimeOffset? ArchivedAt,
    int RecallCount,
    DateTimeOffset? LastRecalledAt,
    string? SourceLongId,
    MemoryLayer Layer,
    string FilePath,
    string BodyMarkdown);

public sealed record MemorySearchHit(
    string Id,
    string Title,
    string Summary,
    IReadOnlyList<string> Tags,
    MemoryLayer Layer);

public sealed record MemoryForgetResult(
    bool Found,
    string QueryOrId,
    string? Title,
    IReadOnlyList<string> RemovedIds,
    bool ShortMemoryChanged);

public sealed record MemoryStatus(
    int ShortLimit,
    int ShortCount,
    int LongCount,
    IReadOnlyList<string> ShortTitles,
    IReadOnlyList<string> LongTitles);