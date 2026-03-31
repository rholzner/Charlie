namespace Charlie.Tests;

public class TaskStoreTests
{
    [Fact]
    public async Task EnsureInitializedAsync_CreatesTaskFoldersRulesAndRegister()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);

            await store.EnsureInitializedAsync();

            Assert.True(Directory.Exists(Path.Combine(rootPath, "not-started")));
            Assert.True(Directory.Exists(Path.Combine(rootPath, "in-progress")));
            Assert.True(Directory.Exists(Path.Combine(rootPath, "completed")));
            Assert.True(File.Exists(Path.Combine(rootPath, "RULES.md")));
            Assert.True(File.Exists(Path.Combine(rootPath, "REGISTER.md")));

            var rules = await File.ReadAllTextAsync(Path.Combine(rootPath, "RULES.md"));
            Assert.Contains("4", rules);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task CreateTaskAsync_CreatesNotStartedTask_AndUpdatesRegister()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);

            var task = await store.CreateTaskAsync(
                title: "Build task tools",
                goal: "Add explicit Copilot task tools.",
                priority: "high",
                tags: "tasks,tools",
                model: "gpt-4.1",
                sessionId: "session-1");

            Assert.Equal(TaskWorkflowStatus.NotStarted, task.Status);
            Assert.False(task.Selected);

            var register = await File.ReadAllTextAsync(Path.Combine(rootPath, "REGISTER.md"));
            Assert.Contains("Build task tools", register);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task SelectTaskAsync_MarksOnlyOneTaskSelected_AndMovesItToInProgress()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var first = await store.CreateTaskAsync("First task", "First goal", "medium", null, "gpt-4.1", "session-1");
            var second = await store.CreateTaskAsync("Second task", "Second goal", "medium", null, "gpt-4.1", "session-1");

            await store.SelectTaskAsync(first.Id);
            var selected = await store.SelectTaskAsync(second.Id);

            Assert.NotNull(selected);
            Assert.Equal(TaskWorkflowStatus.InProgress, selected!.Status);
            Assert.True(selected.Selected);

            var allTasks = await store.ListTasksAsync(string.Empty, string.Empty, 10);
            Assert.Single(allTasks.Where(task => task.Selected));
            Assert.Equal(second.Id, allTasks.Single(task => task.Selected).Id);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task UpdateProgressAsync_AppendsProgress_AndKeepsTaskSelected()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var task = await store.CreateTaskAsync("Update docs", "Refresh README", "medium", null, "gpt-4.1", "session-1");

            await store.SelectTaskAsync(task.Id);
            var updated = await store.UpdateProgressAsync(task.Id, "Added memory tool docs.", "Review task prompt section.");

            Assert.NotNull(updated);
            Assert.Equal(TaskWorkflowStatus.InProgress, updated!.Status);
            Assert.True(updated.Selected);
            Assert.Contains("Added memory tool docs.", updated.ProgressEntries);
            Assert.Equal("Review task prompt section.", updated.NextStep);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task PostponeTaskAsync_SetsPostponeMetadata_AndClearsSelection()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var task = await store.CreateTaskAsync("Wait for user input", "Need answer on API shape", "medium", null, "gpt-4.1", "session-1");

            await store.SelectTaskAsync(task.Id);
            var updated = await store.PostponeTaskAsync(task.Id, "Blocked on user decision.", "2026-04-02");

            Assert.NotNull(updated);
            Assert.False(updated!.Selected);
            Assert.Equal("Blocked on user decision.", updated.PostponeReason);
            Assert.Equal(DateTimeOffset.Parse("2026-04-02"), updated.PostponedUntil);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task CompleteTaskAsync_MovesTaskToCompleted_AndClearsSelection()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var task = await store.CreateTaskAsync("Ship task system", "Implement first task version", "high", null, "gpt-4.1", "session-1");

            await store.SelectTaskAsync(task.Id);
            var completed = await store.CompleteTaskAsync(task.Id, "Task tools are working.");

            Assert.NotNull(completed);
            Assert.Equal(TaskWorkflowStatus.Completed, completed!.Status);
            Assert.False(completed.Selected);
            Assert.Contains("Task tools are working.", completed.HistoryEntries.Last());
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task CompleteTaskWithStateAsync_OnlyMarksNewCompletionOnce()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var task = await store.CreateTaskAsync("Capture release note", "Write durable completion summary", "high", "release", "gpt-4.1", "session-1");

            var firstCompletion = await store.CompleteTaskWithStateAsync(task.Id, "Release note written.");
            var secondCompletion = await store.CompleteTaskWithStateAsync(task.Id, "Release note written again.");

            Assert.NotNull(firstCompletion.Task);
            Assert.True(firstCompletion.WasCompletedNow);
            Assert.False(firstCompletion.WasAlreadyCompleted);

            Assert.NotNull(secondCompletion.Task);
            Assert.False(secondCompletion.WasCompletedNow);
            Assert.True(secondCompletion.WasAlreadyCompleted);
            Assert.Single(secondCompletion.Task!.HistoryEntries.Where(entry => entry.Contains("Completed:", StringComparison.Ordinal)));
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task BuildActiveTaskContextAsync_IncludesSelectedTask_AndMentionsPostponedCount()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownTaskStore(rootPath, activeContextLimit: 4);
            var first = await store.CreateTaskAsync("Selected task", "Important current task", "high", null, "gpt-4.1", "session-1");
            var second = await store.CreateTaskAsync("Postponed task", "Later task", "low", null, "gpt-4.1", "session-1");

            await store.SelectTaskAsync(first.Id);
            await store.PostponeTaskAsync(second.Id, "Later", "2026-04-05");

            var context = await store.BuildActiveTaskContextAsync();

            Assert.Contains("Selected task", context);
            Assert.Contains("one selected task", context, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Postponed tasks not loaded", context);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    private static string CreateTempRoot()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "Charlie.Tasks.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        return rootPath;
    }

    private static void DeleteTempRoot(string rootPath)
    {
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }
}