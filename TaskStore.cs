using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed class MarkdownTaskStore
{
    private readonly string _rootPath;
    private readonly string _notStartedPath;
    private readonly string _inProgressPath;
    private readonly string _completedPath;

    public MarkdownTaskStore(string rootPath, int activeContextLimit = 6)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("A root path is required.", nameof(rootPath));
        }

        if (activeContextLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(activeContextLimit), "Active context limit must be at least 1.");
        }

        _rootPath = rootPath;
        _notStartedPath = Path.Combine(rootPath, "not-started");
        _inProgressPath = Path.Combine(rootPath, "in-progress");
        _completedPath = Path.Combine(rootPath, "completed");
        ActiveContextLimit = activeContextLimit;
    }

    public int ActiveContextLimit { get; }

    public async Task EnsureInitializedAsync()
    {
        Directory.CreateDirectory(_rootPath);
        Directory.CreateDirectory(_notStartedPath);
        Directory.CreateDirectory(_inProgressPath);
        Directory.CreateDirectory(_completedPath);

        await EnsureFileAsync(Path.Combine(_rootPath, "RULES.md"), BuildRules());
        await RebuildRegisterAsync();
    }

    public async Task<StoredTask> CreateTaskAsync(string title, string goal, string priority, string? tags, string model, string sessionId)
    {
        await EnsureInitializedAsync();

        var createdAt = DateTimeOffset.UtcNow;
        var task = new StoredTask(
            Id: CreateId(),
            Title: CreateTitle(title),
            Goal: NormalizeLine(goal, fallback: "No goal recorded."),
            Priority: NormalizePriority(priority),
            Tags: ParseTags(tags),
            CreatedAt: createdAt,
            UpdatedAt: createdAt,
            Model: model.Trim(),
            SessionId: sessionId.Trim(),
            Status: TaskWorkflowStatus.NotStarted,
            Selected: false,
            PostponedUntil: null,
            PostponeReason: null,
            ProgressEntries: [],
            NextStep: null,
            HistoryEntries: ["Created task."],
            FilePath: string.Empty,
            BodyMarkdown: string.Empty);

        return await WriteNewTaskAsync(task);
    }

    public async Task<IReadOnlyList<TaskListItem>> ListTasksAsync(string? statusFilter = null, string? query = null, int maxResults = 10)
    {
        await EnsureInitializedAsync();

        var tasks = await LoadEntriesAsync();
        IEnumerable<StoredTask> filtered = tasks;

        if (!string.IsNullOrWhiteSpace(statusFilter) &&
            !string.Equals(statusFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(task => MatchesStatusFilter(task, statusFilter));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered
                .Select(task => new { Task = task, Score = Score(task, query) })
                .Where(candidate => candidate.Score > 0)
                .OrderByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.Task.UpdatedAt)
                .Select(candidate => candidate.Task);
        }
        else
        {
            filtered = OrderTasks(filtered);
        }

        return filtered
            .Take(maxResults < 1 ? 10 : maxResults)
            .Select(task => new TaskListItem(
                task.Id,
                task.Title,
                task.Status,
                task.Selected,
                task.Priority,
                task.Tags,
                task.NextStep,
                task.PostponedUntil,
                task.PostponeReason))
            .ToArray();
    }

    public async Task<StoredTask?> GetByIdAsync(string taskId)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var tasks = await LoadEntriesAsync();
        return tasks.FirstOrDefault(task => string.Equals(task.Id, taskId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<StoredTask?> SelectTaskAsync(string taskIdOrQuery)
    {
        await EnsureInitializedAsync();

        var tasks = await LoadEntriesAsync();
        var target = ResolveTask(tasks, taskIdOrQuery);
        if (target is null)
        {
            return null;
        }

        var changedTasks = new List<StoredTask>();
        var updatedAt = DateTimeOffset.UtcNow;

        foreach (var task in tasks.Where(task => task.Selected && !string.Equals(task.Id, target.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var cleared = task with
            {
                Selected = false,
                UpdatedAt = updatedAt,
            };
            await WriteTaskAsync(cleared, task.FilePath);
            changedTasks.Add(cleared);
        }

        var selectedTask = target with
        {
            Status = target.Status == TaskWorkflowStatus.Completed ? TaskWorkflowStatus.Completed : TaskWorkflowStatus.InProgress,
            Selected = true,
            PostponedUntil = null,
            PostponeReason = null,
            UpdatedAt = updatedAt,
            HistoryEntries = AppendEntry(target.HistoryEntries, "Selected for active work."),
        };

        await WriteTaskAsync(selectedTask, target.FilePath);
        await RebuildRegisterAsync();
        return selectedTask;
    }

    public async Task<StoredTask?> UpdateProgressAsync(string taskIdOrQuery, string progressNote, string? nextStep)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(progressNote))
        {
            return null;
        }

        var tasks = await LoadEntriesAsync();
        var target = ResolveTask(tasks, taskIdOrQuery);
        if (target is null)
        {
            return null;
        }

        var updated = target with
        {
            Status = target.Status == TaskWorkflowStatus.Completed ? TaskWorkflowStatus.Completed : TaskWorkflowStatus.InProgress,
            UpdatedAt = DateTimeOffset.UtcNow,
            PostponedUntil = null,
            PostponeReason = null,
            ProgressEntries = AppendEntry(target.ProgressEntries, NormalizeLine(progressNote, fallback: "Progress updated.")),
            NextStep = string.IsNullOrWhiteSpace(nextStep) ? target.NextStep : NormalizeLine(nextStep, fallback: null),
            HistoryEntries = AppendEntry(target.HistoryEntries, "Progress updated."),
        };

        await WriteTaskAsync(updated, target.FilePath);
        await RebuildRegisterAsync();
        return updated;
    }

    public async Task<StoredTask?> PostponeTaskAsync(string taskIdOrQuery, string reason, string? postponedUntil)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        var tasks = await LoadEntriesAsync();
        var target = ResolveTask(tasks, taskIdOrQuery);
        if (target is null)
        {
            return null;
        }

        var updated = target with
        {
            Selected = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            PostponedUntil = ParseNullableDate(postponedUntil),
            PostponeReason = NormalizeLine(reason, fallback: "Postponed."),
            HistoryEntries = AppendEntry(target.HistoryEntries, $"Postponed: {NormalizeLine(reason, fallback: "Postponed.")}"),
        };

        await WriteTaskAsync(updated, target.FilePath);
        await RebuildRegisterAsync();
        return updated;
    }

    public async Task<StoredTask?> CompleteTaskAsync(string taskIdOrQuery, string completionNote)
    {
        var result = await CompleteTaskWithStateAsync(taskIdOrQuery, completionNote);
        return result.Task;
    }

    public async Task<TaskCompletionResult> CompleteTaskWithStateAsync(string taskIdOrQuery, string completionNote)
    {
        await EnsureInitializedAsync();

        if (string.IsNullOrWhiteSpace(completionNote))
        {
            return new TaskCompletionResult(null, false, false);
        }

        var tasks = await LoadEntriesAsync();
        var target = ResolveTask(tasks, taskIdOrQuery);
        if (target is null)
        {
            return new TaskCompletionResult(null, false, false);
        }

        if (target.Status == TaskWorkflowStatus.Completed)
        {
            return new TaskCompletionResult(target, false, true);
        }

        var updated = target with
        {
            Status = TaskWorkflowStatus.Completed,
            Selected = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            PostponedUntil = null,
            PostponeReason = null,
            NextStep = null,
            HistoryEntries = AppendEntry(target.HistoryEntries, $"Completed: {NormalizeLine(completionNote, fallback: "Completed.")}"),
        };

        await WriteTaskAsync(updated, target.FilePath);
        await RebuildRegisterAsync();
        return new TaskCompletionResult(updated, true, false);
    }

    public async Task<TaskStatusSnapshot> GetStatusAsync()
    {
        await EnsureInitializedAsync();

        var tasks = await LoadEntriesAsync();
        var ordered = OrderTasks(tasks).ToArray();

        return new TaskStatusSnapshot(
            NotStartedCount: tasks.Count(task => task.Status == TaskWorkflowStatus.NotStarted),
            InProgressCount: tasks.Count(task => task.Status == TaskWorkflowStatus.InProgress),
            CompletedCount: tasks.Count(task => task.Status == TaskWorkflowStatus.Completed),
            SelectedTaskTitle: tasks.FirstOrDefault(task => task.Selected)?.Title,
            ActiveTaskTitles: ordered
                .Where(task => task.Status != TaskWorkflowStatus.Completed)
                .Take(ActiveContextLimit)
                .Select(task => task.Title)
                .ToArray(),
            PostponedCount: tasks.Count(task => task.Status != TaskWorkflowStatus.Completed && task.PostponedUntil is not null));
    }

    public async Task<string> BuildStatusTextAsync()
    {
        var status = await GetStatusAsync();
        var builder = new StringBuilder();

        builder.AppendLine($"Not started: {status.NotStartedCount}");
        builder.AppendLine($"In progress: {status.InProgressCount}");
        builder.AppendLine($"Completed: {status.CompletedCount}");
        builder.AppendLine($"Postponed: {status.PostponedCount}");
        builder.AppendLine();
        builder.AppendLine(status.SelectedTaskTitle is null
            ? "Selected task: none"
            : $"Selected task: {status.SelectedTaskTitle}");
        builder.AppendLine();
        builder.AppendLine("Register: tasks/REGISTER.md");

        if (status.ActiveTaskTitles.Count > 0)
        {
            builder.AppendLine("Active task context:");
            foreach (var title in status.ActiveTaskTitles)
            {
                builder.AppendLine($"- {title}");
            }
        }

        return builder.ToString().Trim();
    }

    public async Task<string> BuildActiveTaskContextAsync()
    {
        await EnsureInitializedAsync();

        var tasks = await LoadEntriesAsync();
        if (tasks.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        var selectedTask = tasks.FirstOrDefault(task => task.Selected);
        var activeTasks = OrderTasks(tasks)
            .Where(task => task.Status != TaskWorkflowStatus.Completed && task.PostponedUntil is null)
            .Take(ActiveContextLimit)
            .ToArray();
        var postponedCount = tasks.Count(task => task.Status != TaskWorkflowStatus.Completed && task.PostponedUntil is not null);

        builder.AppendLine("Markdown task system loaded for this session.");
        builder.AppendLine($"Only one selected task should be active at a time. Active task context includes up to {ActiveContextLimit} tasks.");

        if (selectedTask is not null)
        {
            builder.AppendLine();
            builder.AppendLine("## Current selected task");
            builder.AppendLine($"- {selectedTask.Title} [{FormatStatus(selectedTask.Status)}]");
            builder.AppendLine($"  Goal: {selectedTask.Goal}");
            if (!string.IsNullOrWhiteSpace(selectedTask.NextStep))
            {
                builder.AppendLine($"  Next step: {selectedTask.NextStep}");
            }
        }

        if (activeTasks.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Active tasks");

            foreach (var task in activeTasks)
            {
                var selectedSuffix = task.Selected ? ", selected" : string.Empty;
                builder.AppendLine($"- {task.Title} [{FormatStatus(task.Status)}{selectedSuffix}] ({task.Priority})");
                if (!string.IsNullOrWhiteSpace(task.NextStep))
                {
                    builder.AppendLine($"  Next step: {task.NextStep}");
                }
            }
        }

        if (postponedCount > 0)
        {
            builder.AppendLine();
            builder.AppendLine($"Postponed tasks not loaded into active context: {postponedCount}. Use task_list or task_read when needed.");
        }

        return builder.ToString().Trim();
    }

    private async Task<List<StoredTask>> LoadEntriesAsync()
    {
        var tasks = new List<StoredTask>();

        foreach (var folderPath in new[] { _notStartedPath, _inProgressPath, _completedPath })
        {
            if (!Directory.Exists(folderPath))
            {
                continue;
            }

            foreach (var filePath in Directory.GetFiles(folderPath, "*.md"))
            {
                var fileName = Path.GetFileName(filePath);
                if (string.Equals(fileName, "RULES.md", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "REGISTER.md", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                tasks.Add(await ReadEntryAsync(filePath));
            }
        }

        return OrderTasks(tasks).ToList();
    }

    private async Task<StoredTask> ReadEntryAsync(string filePath)
    {
        var text = await File.ReadAllTextAsync(filePath);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        if (lines.Length < 3 || lines[0] != "---")
        {
            throw new InvalidDataException($"Task file '{filePath}' does not have valid metadata.");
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
        return new StoredTask(
            Id: GetRequired(metadata, "id"),
            Title: GetRequired(metadata, "title"),
            Goal: GetOptional(metadata, "goal") ?? "No goal recorded.",
            Priority: GetOptional(metadata, "priority") ?? "medium",
            Tags: ParseTags(GetOptional(metadata, "tags")),
            CreatedAt: DateTimeOffset.Parse(GetRequired(metadata, "createdAt")),
            UpdatedAt: DateTimeOffset.Parse(GetRequired(metadata, "updatedAt")),
            Model: GetOptional(metadata, "model") ?? string.Empty,
            SessionId: GetOptional(metadata, "sessionId") ?? string.Empty,
            Status: Enum.TryParse<TaskWorkflowStatus>(GetOptional(metadata, "status"), ignoreCase: true, out var status)
                ? status
                : TaskWorkflowStatus.NotStarted,
            Selected: bool.TryParse(GetOptional(metadata, "selected"), out var selected) && selected,
            PostponedUntil: ParseNullableDate(GetOptional(metadata, "postponedUntil")),
            PostponeReason: GetOptional(metadata, "postponeReason"),
            ProgressEntries: ParseList(GetOptional(metadata, "progressEntries")),
            NextStep: GetOptional(metadata, "nextStep"),
            HistoryEntries: ParseList(GetOptional(metadata, "historyEntries")),
            FilePath: filePath,
            BodyMarkdown: body);
    }

    private async Task<StoredTask> WriteNewTaskAsync(StoredTask task)
    {
        var filePath = BuildEntryPath(GetFolderForStatus(task.Status), task);
        var persisted = task with { FilePath = filePath };
        await WriteTaskAsync(persisted, previousFilePath: null);
        await RebuildRegisterAsync();
        return persisted with { BodyMarkdown = BuildBodyMarkdown(persisted) };
    }

    private async Task WriteTaskAsync(StoredTask task, string? previousFilePath)
    {
        var filePath = BuildEntryPath(GetFolderForStatus(task.Status), task);
        var persisted = task with
        {
            FilePath = filePath,
            BodyMarkdown = BuildBodyMarkdown(task),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"id: {persisted.Id}");
        builder.AppendLine($"title: {ToMetadataValue(persisted.Title)}");
        builder.AppendLine($"goal: {ToMetadataValue(persisted.Goal)}");
        builder.AppendLine($"status: {persisted.Status}");
        builder.AppendLine($"priority: {persisted.Priority}");
        builder.AppendLine($"selected: {persisted.Selected}");
        builder.AppendLine($"createdAt: {persisted.CreatedAt:O}");
        builder.AppendLine($"updatedAt: {persisted.UpdatedAt:O}");
        builder.AppendLine($"model: {ToMetadataValue(persisted.Model)}");
        builder.AppendLine($"sessionId: {ToMetadataValue(persisted.SessionId)}");
        builder.AppendLine($"tags: {string.Join(",", persisted.Tags)}");
        builder.AppendLine($"postponedUntil: {FormatNullableDate(persisted.PostponedUntil)}");
        builder.AppendLine($"postponeReason: {ToMetadataValue(persisted.PostponeReason)}");
        builder.AppendLine($"nextStep: {ToMetadataValue(persisted.NextStep)}");
        builder.AppendLine($"progressEntries: {SerializeList(persisted.ProgressEntries)}");
        builder.AppendLine($"historyEntries: {SerializeList(persisted.HistoryEntries)}");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine(persisted.BodyMarkdown.Trim());
        builder.AppendLine();

        await File.WriteAllTextAsync(filePath, builder.ToString());

        if (!string.IsNullOrWhiteSpace(previousFilePath) &&
            !string.Equals(previousFilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(previousFilePath))
        {
            File.Delete(previousFilePath);
        }
    }

    private async Task RebuildRegisterAsync()
    {
        Directory.CreateDirectory(_rootPath);

        var tasks = await LoadEntriesAsync();
        var registerPath = Path.Combine(_rootPath, "REGISTER.md");
        var builder = new StringBuilder();

        builder.AppendLine("# Task Register");
        builder.AppendLine();
        builder.AppendLine("This file tracks all markdown tasks, their current status, selection state, and postponement metadata.");
        builder.AppendLine();

        if (tasks.Count == 0)
        {
            builder.AppendLine("_No tasks yet._");
        }
        else
        {
            builder.AppendLine("| File | Title | Status | Selected | Priority | Postponed Until | Next Step |");
            builder.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");

            foreach (var task in tasks)
            {
                builder.AppendLine($"| {EscapeTableCell(Path.GetFileName(task.FilePath))} | {EscapeTableCell(task.Title)} | {FormatStatus(task.Status)} | {(task.Selected ? "yes" : "no")} | {EscapeTableCell(task.Priority)} | {FormatRegisterDate(task.PostponedUntil)} | {EscapeTableCell(task.NextStep ?? string.Empty)} |");
            }
        }

        await File.WriteAllTextAsync(registerPath, builder.ToString());
    }

    private static IEnumerable<StoredTask> OrderTasks(IEnumerable<StoredTask> tasks)
    {
        return tasks
            .OrderByDescending(task => task.Selected)
            .ThenBy(task => GetStatusRank(task.Status))
            .ThenBy(task => task.PostponedUntil is not null)
            .ThenByDescending(task => task.UpdatedAt)
            .ThenBy(task => task.Title, StringComparer.OrdinalIgnoreCase);
    }

    private static bool MatchesStatusFilter(StoredTask task, string? statusFilter)
    {
        var normalized = statusFilter?.Trim().ToLowerInvariant();

        return normalized switch
        {
            "active" => task.Status != TaskWorkflowStatus.Completed,
            "not-started" or "notstarted" => task.Status == TaskWorkflowStatus.NotStarted,
            "in-progress" or "inprogress" => task.Status == TaskWorkflowStatus.InProgress,
            "completed" or "complete" => task.Status == TaskWorkflowStatus.Completed,
            _ => task.Status.ToString().Equals(statusFilter, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static StoredTask? ResolveTask(IReadOnlyList<StoredTask> tasks, string taskIdOrQuery)
    {
        var lookup = taskIdOrQuery?.Trim() ?? string.Empty;
        if (lookup.Length == 0)
        {
            return null;
        }

        var byId = tasks.FirstOrDefault(task => string.Equals(task.Id, lookup, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        return tasks
            .Select(task => new { Task = task, Score = Score(task, lookup) })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Task.Selected)
            .ThenByDescending(candidate => candidate.Task.UpdatedAt)
            .Select(candidate => candidate.Task)
            .FirstOrDefault();
    }

    private static int Score(StoredTask task, string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return 0;
        }

        var score = 0;
        foreach (var term in terms)
        {
            if (task.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
            }

            if (task.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                score += 4;
            }

            if (task.Goal.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 3;
            }

            if (!string.IsNullOrWhiteSpace(task.NextStep) && task.NextStep.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }

            if (task.ProgressEntries.Any(entry => entry.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                score += 1;
            }
        }

        return score;
    }

    private string BuildRules()
    {
        return string.Join(Environment.NewLine, [
            "# Task System Rules",
            string.Empty,
            "- Tasks are stored separately from conversational memory.",
            "- Use `tasks/not-started`, `tasks/in-progress`, and `tasks/completed` to reflect the current workflow state.",
            "- Keep at most one task selected for active work at a time.",
            "- Use postponement metadata instead of deleting tasks that should resume later.",
            $"- Active task context should stay concise and include at most {ActiveContextLimit} tasks at session start.",
            "- Every task must remain listed in `tasks/REGISTER.md`.",
        ]);
    }

    private string BuildEntryPath(string folderPath, StoredTask task)
    {
        var fileName = $"{task.Id}-{Slugify(task.Title)}.md";
        return Path.Combine(folderPath, fileName);
    }

    private string GetFolderForStatus(TaskWorkflowStatus status)
    {
        return status switch
        {
            TaskWorkflowStatus.NotStarted => _notStartedPath,
            TaskWorkflowStatus.InProgress => _inProgressPath,
            TaskWorkflowStatus.Completed => _completedPath,
            _ => _notStartedPath,
        };
    }

    private static string BuildBodyMarkdown(StoredTask task)
    {
        var builder = new StringBuilder();

        builder.AppendLine($"# {task.Title}");
        builder.AppendLine();
        builder.AppendLine("## Goal");
        builder.AppendLine(task.Goal);
        builder.AppendLine();
        builder.AppendLine("## Status");
        builder.AppendLine($"- Workflow state: {FormatStatus(task.Status)}");
        builder.AppendLine($"- Selected: {(task.Selected ? "yes" : "no")}");
        builder.AppendLine($"- Priority: {task.Priority}");
        if (task.PostponedUntil is not null)
        {
            builder.AppendLine($"- Postponed until: {task.PostponedUntil:yyyy-MM-dd}");
        }
        if (!string.IsNullOrWhiteSpace(task.PostponeReason))
        {
            builder.AppendLine($"- Postpone reason: {task.PostponeReason}");
        }
        builder.AppendLine();
        builder.AppendLine("## Next Step");
        builder.AppendLine(string.IsNullOrWhiteSpace(task.NextStep) ? "_No next step recorded._" : task.NextStep);
        builder.AppendLine();
        builder.AppendLine("## Progress");
        AppendList(builder, task.ProgressEntries, "_No progress yet._");
        builder.AppendLine();
        builder.AppendLine("## History");
        AppendList(builder, task.HistoryEntries, "_No history yet._");

        return builder.ToString().Trim();
    }

    private static void AppendList(StringBuilder builder, IReadOnlyList<string> entries, string emptyMessage)
    {
        if (entries.Count == 0)
        {
            builder.AppendLine(emptyMessage);
            return;
        }

        foreach (var entry in entries)
        {
            builder.AppendLine($"- {entry}");
        }
    }

    private static IReadOnlyList<string> AppendEntry(IReadOnlyList<string> entries, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return entries;
        }

        return [.. entries, value.Trim()];
    }

    private static string CreateId()
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var suffix = Guid.NewGuid().ToString("N")[..6];
        return $"{timestamp}-{suffix}";
    }

    private static string CreateTitle(string title)
    {
        var normalized = NormalizeLine(title, fallback: "Untitled task");
        return normalized.Length <= 80 ? normalized : normalized[..77].TrimEnd() + "...";
    }

    private static string NormalizePriority(string priority)
    {
        var normalized = priority?.Trim().ToLowerInvariant();
        return normalized is "low" or "medium" or "high" or "critical"
            ? normalized
            : "medium";
    }

    private static string NormalizeLine(string? value, string? fallback)
    {
        var normalized = Regex.Replace(value?.Trim() ?? string.Empty, "\\s+", " ");
        return normalized.Length == 0 ? fallback ?? string.Empty : normalized;
    }

    private static IReadOnlyList<string> ParseTags(string? tags)
    {
        return string.IsNullOrWhiteSpace(tags)
            ? []
            : tags
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(tag => tag.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    private static string SerializeList(IReadOnlyList<string> values)
    {
        return JsonSerializer.Serialize(values);
    }

    private static IReadOnlyList<string> ParseList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(value) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string ToMetadataValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : Regex.Replace(value.Trim(), "\\s+", " ");
    }

    private static string? GetOptional(Dictionary<string, string> metadata, string key)
    {
        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    private static string GetRequired(Dictionary<string, string> metadata, string key)
    {
        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidDataException($"Missing required metadata field '{key}'.");
    }

    private static DateTimeOffset? ParseNullableDate(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : DateTimeOffset.Parse(value);
    }

    private static string FormatNullableDate(DateTimeOffset? value)
    {
        return value?.ToString("O") ?? string.Empty;
    }

    private static string FormatRegisterDate(DateTimeOffset? value)
    {
        return value?.UtcDateTime.ToString("yyyy-MM-dd") ?? string.Empty;
    }

    private static string FormatStatus(TaskWorkflowStatus status)
    {
        return status switch
        {
            TaskWorkflowStatus.NotStarted => "not-started",
            TaskWorkflowStatus.InProgress => "in-progress",
            TaskWorkflowStatus.Completed => "completed",
            _ => status.ToString().ToLowerInvariant(),
        };
    }

    private static int GetStatusRank(TaskWorkflowStatus status)
    {
        return status switch
        {
            TaskWorkflowStatus.InProgress => 0,
            TaskWorkflowStatus.NotStarted => 1,
            TaskWorkflowStatus.Completed => 2,
            _ => 3,
        };
    }

    private static string Slugify(string value)
    {
        var slug = Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0)
        {
            slug = "task";
        }

        return slug.Length <= 40 ? slug : slug[..40].Trim('-');
    }

    private static string EscapeTableCell(string value)
    {
        return value.Replace("|", "/", StringComparison.Ordinal).Replace(Environment.NewLine, " ", StringComparison.Ordinal);
    }

    private static async Task EnsureFileAsync(string path, string content)
    {
        if (!File.Exists(path))
        {
            await File.WriteAllTextAsync(path, content + Environment.NewLine);
        }
    }
}

public enum TaskWorkflowStatus
{
    NotStarted,
    InProgress,
    Completed,
}

public sealed record StoredTask(
    string Id,
    string Title,
    string Goal,
    string Priority,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Model,
    string SessionId,
    TaskWorkflowStatus Status,
    bool Selected,
    DateTimeOffset? PostponedUntil,
    string? PostponeReason,
    IReadOnlyList<string> ProgressEntries,
    string? NextStep,
    IReadOnlyList<string> HistoryEntries,
    string FilePath,
    string BodyMarkdown);

public sealed record TaskListItem(
    string Id,
    string Title,
    TaskWorkflowStatus Status,
    bool Selected,
    string Priority,
    IReadOnlyList<string> Tags,
    string? NextStep,
    DateTimeOffset? PostponedUntil,
    string? PostponeReason);

public sealed record TaskStatusSnapshot(
    int NotStartedCount,
    int InProgressCount,
    int CompletedCount,
    string? SelectedTaskTitle,
    IReadOnlyList<string> ActiveTaskTitles,
    int PostponedCount);

public sealed record TaskCompletionResult(
    StoredTask? Task,
    bool WasCompletedNow,
    bool WasAlreadyCompleted);