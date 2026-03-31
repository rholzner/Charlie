namespace Charlie.Tests;

public class MemoryStoreTests
{
    [Fact]
    public async Task EnsureInitializedAsync_CreatesMemoryFoldersRulesAndRegister()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 2);

            await store.EnsureInitializedAsync();

            Assert.True(Directory.Exists(Path.Combine(rootPath, "short")));
            Assert.True(Directory.Exists(Path.Combine(rootPath, "long")));
            Assert.True(File.Exists(Path.Combine(rootPath, "short", "RULES.md")));
            Assert.True(File.Exists(Path.Combine(rootPath, "long", "RULES.md")));
            Assert.True(File.Exists(Path.Combine(rootPath, "long", "REGISTER.md")));

            var shortRules = await File.ReadAllTextAsync(Path.Combine(rootPath, "short", "RULES.md"));
            Assert.Contains("2", shortRules);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task RememberTurnAsync_PersistsExactShortMemory_AndBuildsStartupContext()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 2);

            await store.RememberTurnAsync(
                prompt: "Explain how session resume works.",
                assistantResponse: "Use ResumeSessionAsync with a stable session id.",
                model: "gpt-4.1",
                sessionId: "session-1");

            var context = await store.BuildShortMemoryContextAsync();
            Assert.Contains("Explain how session resume works.", context);
            Assert.Contains("Use ResumeSessionAsync", context);

            var shortFiles = Directory.GetFiles(Path.Combine(rootPath, "short"), "*.md")
                .Where(path => !path.EndsWith("RULES.md", StringComparison.Ordinal))
                .ToArray();

            Assert.Single(shortFiles);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task RememberTurnAsync_ArchivesOldestShortMemory_WhenLimitIsExceeded()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 1);

            await store.RememberTurnAsync("First task", "First response", "gpt-4.1", "session-1");
            await store.RememberTurnAsync("Second task", "Second response", "gpt-4.1", "session-1");

            var shortFiles = Directory.GetFiles(Path.Combine(rootPath, "short"), "*.md")
                .Where(path => !path.EndsWith("RULES.md", StringComparison.Ordinal))
                .ToArray();
            var longFiles = Directory.GetFiles(Path.Combine(rootPath, "long"), "*.md")
                .Where(path => !path.EndsWith("RULES.md", StringComparison.Ordinal) && !path.EndsWith("REGISTER.md", StringComparison.Ordinal))
                .ToArray();

            Assert.Single(shortFiles);
            Assert.Single(longFiles);

            var shortContext = await store.BuildShortMemoryContextAsync();
            Assert.DoesNotContain("First task", shortContext);
            Assert.Contains("Second task", shortContext);

            var register = await File.ReadAllTextAsync(Path.Combine(rootPath, "long", "REGISTER.md"));
            Assert.Contains("First task", register);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task RecallAsync_PullsLongMemoryBackIntoShortMemory_AndUpdatesRecallMetadata()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 1);

            await store.RememberTurnAsync("Weather in Stockholm", "Cold and sunny.", "gpt-4.1", "session-1");
            await store.RememberTurnAsync("Build status", "All tests pass.", "gpt-4.1", "session-1");

            var recalled = await store.RecallAsync("stockholm");

            Assert.NotNull(recalled);
            Assert.Equal("Weather in Stockholm", recalled!.Title);

            var shortContext = await store.BuildShortMemoryContextAsync();
            Assert.Contains("Weather in Stockholm", shortContext);

            var longFiles = Directory.GetFiles(Path.Combine(rootPath, "long"), "*.md")
                .Where(path => !path.EndsWith("RULES.md", StringComparison.Ordinal) && !path.EndsWith("REGISTER.md", StringComparison.Ordinal))
                .ToArray();
            var recalledLongFile = longFiles.Single(path => Path.GetFileName(path).Contains("weather-in-stockholm", StringComparison.Ordinal));
            var longContent = await File.ReadAllTextAsync(recalledLongFile);

            Assert.Contains("recallCount: 1", longContent);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task SearchAsync_ReturnsMatchingReferences_FromShortAndLongMemory()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 1);

            await store.RememberTurnAsync("Weather in Stockholm", "Cold and sunny.", "gpt-4.1", "session-1");
            await store.RememberTurnAsync("Build status", "All tests pass.", "gpt-4.1", "session-1");

            var results = await store.SearchAsync("stockholm");

            Assert.NotEmpty(results);
            Assert.Contains(results, result => result.Title == "Weather in Stockholm");
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task GetByIdAsync_ReturnsSpecificMemory()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 2);
            var entry = await store.RememberTurnAsync("Remember the deployment checklist", "Tests, build, deploy.", "gpt-4.1", "session-1");

            var loaded = await store.GetByIdAsync(entry.Id);

            Assert.NotNull(loaded);
            Assert.Equal(entry.Title, loaded!.Title);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task WriteNoteAsync_CreatesDurableShortMemoryNote()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 2);

            var note = await store.WriteNoteAsync(
                title: "Deployment decision",
                summary: "Keep the sample on .NET 8.",
                details: "The SDK sample and tests are already aligned with net8.0.",
                tags: "decision,dotnet,net8",
                model: "gpt-4.1",
                sessionId: "session-1");

            var context = await store.BuildShortMemoryContextAsync();

            Assert.Contains("Deployment decision", context);
            Assert.Contains("Keep the sample on .NET 8.", context);
            Assert.Equal(MemoryLayer.Short, note.Layer);
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    [Fact]
    public async Task ForgetAsync_RemovesMatchingMemory_FromLongAndShortLayers()
    {
        var rootPath = CreateTempRoot();

        try
        {
            var store = new MarkdownMemoryStore(rootPath, shortMemoryLimit: 1);

            await store.RememberTurnAsync("Weather in Stockholm", "Cold and sunny.", "gpt-4.1", "session-1");
            await store.RememberTurnAsync("Build status", "All tests pass.", "gpt-4.1", "session-1");
            await store.RecallAsync("stockholm");

            var forgotten = await store.ForgetAsync("stockholm");

            Assert.True(forgotten.Found);
            Assert.Contains("Weather in Stockholm", forgotten.Title);

            var status = await store.GetStatusAsync();
            Assert.DoesNotContain(status.ShortTitles, title => title.Contains("Weather in Stockholm", StringComparison.Ordinal));
            Assert.DoesNotContain(status.LongTitles, title => title.Contains("Weather in Stockholm", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempRoot(rootPath);
        }
    }

    private static string CreateTempRoot()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "Charlie.Tests", Guid.NewGuid().ToString("N"));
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