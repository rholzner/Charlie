namespace Charlie.Tests;

public class TaskMemoryBridgeTests
{
    [Fact]
    public async Task CompleteTaskAndRememberAsync_WritesDurableMemoryOnlyForNewCompletion()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "Charlie.TaskMemory.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);

        try
        {
            var taskStore = new MarkdownTaskStore(Path.Combine(rootPath, "tasks"), activeContextLimit: 4);
            var memoryStore = new MarkdownMemoryStore(Path.Combine(rootPath, "memory"), shortMemoryLimit: 12);

            await taskStore.EnsureInitializedAsync();
            await memoryStore.EnsureInitializedAsync();

            var task = await taskStore.CreateTaskAsync(
                "Bridge task completion into memory",
                "Persist a durable note when task work finishes.",
                "high",
                "tasks,memory",
                "gpt-4.1",
                "session-1");

            await taskStore.UpdateProgressAsync(task.Id, "Added the completion bridge.", "Verify memory output.");

            var firstResult = await CopilotSample.CompleteTaskAndRememberAsync(
                taskStore,
                memoryStore,
                "gpt-4.1",
                () => "session-1",
                task.Id,
                "Bridge shipped.");

            var secondResult = await CopilotSample.CompleteTaskAndRememberAsync(
                taskStore,
                memoryStore,
                "gpt-4.1",
                () => "session-1",
                task.Id,
                "Bridge shipped again.");

            Assert.True(firstResult.Found);
            Assert.Contains("durable project memory", firstResult.Message, StringComparison.OrdinalIgnoreCase);

            var memoryHits = await memoryStore.SearchAsync("Bridge task completion into memory", maxResults: 10);
            var completionMemories = memoryHits.Where(hit => hit.Title.Contains("Bridge task completion into memory", StringComparison.OrdinalIgnoreCase)).ToArray();

            Assert.Single(completionMemories);
            Assert.True(secondResult.Found);
            Assert.Contains("already completed", secondResult.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(rootPath))
            {
                Directory.Delete(rootPath, recursive: true);
            }
        }
    }
}