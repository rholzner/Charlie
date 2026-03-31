using System.IO;

namespace Charlie.Tests;

public class CopilotSampleTests
{
    [Fact]
    public void BuildInitialPrompt_ReturnsNull_WhenNoArgumentsAreProvided()
    {
        var prompt = CopilotSample.BuildInitialPrompt([]);

        Assert.Null(prompt);
    }

    [Fact]
    public void BuildInitialPrompt_JoinsArguments_WhenArgumentsAreProvided()
    {
        var prompt = CopilotSample.BuildInitialPrompt(["Explain", "the", "SDK"]);

        Assert.Equal("Explain the SDK", prompt);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("quit")]
    [InlineData("/exit")]
    [InlineData("/quit")]
    public void IsExitCommand_ReturnsTrue_ForSupportedExitCommands(string input)
    {
        var shouldExit = CopilotSample.IsExitCommand(input);

        Assert.True(shouldExit);
    }

    [Fact]
    public void ChatPrompt_IncludesExitHint()
    {
        Assert.Equal("You (type 'exit' to quit): ", CopilotSample.ChatPrompt);
    }

    [Fact]
    public void TryParseCommand_ReturnsFalse_ForNormalPrompt()
    {
        var wasCommand = CopilotSample.TryParseCommand("Explain the SDK", out var command);

        Assert.False(wasCommand);
        Assert.Equal(ChatCommandKind.None, command.Kind);
    }

    [Fact]
    public void TryParseCommand_ParsesHelpCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/help", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.Help, command.Kind);
    }

    [Fact]
    public void TryParseCommand_ParsesClearCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/clear", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.Clear, command.Kind);
    }

    [Fact]
    public void TryParseCommand_ParsesModelStatusCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/model", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.ShowModel, command.Kind);
        Assert.Null(command.Argument);
    }

    [Fact]
    public void TryParseCommand_ParsesModelSwitchCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/model gpt-5", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.SwitchModel, command.Kind);
        Assert.Equal("gpt-5", command.Argument);
    }

    [Fact]
    public void TryParseCommand_ParsesMemoryStatusCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/memory", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.ShowMemory, command.Kind);
    }

    [Fact]
    public void TryParseCommand_ParsesMemoryRecallCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/memory recall stockholm", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.RecallMemory, command.Kind);
        Assert.Equal("stockholm", command.Argument);
    }

    [Fact]
    public void TryParseCommand_ParsesMemoryForgetCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/memory forget stockholm", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.ForgetMemory, command.Kind);
        Assert.Equal("stockholm", command.Argument);
    }

    [Fact]
    public void TryParseCommand_ParsesTaskStatusCommand()
    {
        var wasCommand = CopilotSample.TryParseCommand("/task", out var command);

        Assert.True(wasCommand);
        Assert.Equal(ChatCommandKind.ShowTasks, command.Kind);
    }

    [Fact]
    public void HelpText_DescribesAvailableCommands()
    {
        Assert.Contains("/help", CopilotSample.HelpText);
        Assert.Contains("/clear", CopilotSample.HelpText);
        Assert.Contains("/model [name]", CopilotSample.HelpText);
        Assert.Contains("/memory", CopilotSample.HelpText);
        Assert.Contains("/memory recall <query>", CopilotSample.HelpText);
        Assert.Contains("/memory forget <query>", CopilotSample.HelpText);
        Assert.Contains("/task", CopilotSample.HelpText);
    }

    [Fact]
    public void BuildMemorySystemPrompt_DescribesMemoryLayoutAndUsage()
    {
        var prompt = CopilotSample.BuildMemorySystemPrompt(12);

        Assert.Contains("memory/short", prompt);
        Assert.Contains("memory/long", prompt);
        Assert.Contains("memory/long/REGISTER.md", prompt);
        Assert.Contains("12", prompt);
        Assert.Contains("memory_status", prompt);
        Assert.Contains("memory_search", prompt);
        Assert.Contains("memory_read", prompt);
        Assert.Contains("memory_write", prompt);
        Assert.Contains("memory_recall", prompt);
        Assert.Contains("memory_forget", prompt);
        Assert.Contains("RULES.md", prompt);

        Assert.True(prompt.IndexOf("memory_search", StringComparison.Ordinal) < prompt.IndexOf("memory_read", StringComparison.Ordinal));
        Assert.True(prompt.IndexOf("memory_read", StringComparison.Ordinal) < prompt.IndexOf("memory_recall", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildTaskSystemPrompt_DescribesTaskLayoutAndTools()
    {
        var prompt = CopilotSample.BuildTaskSystemPrompt(6);

        Assert.Contains("tasks/not-started", prompt);
        Assert.Contains("tasks/in-progress", prompt);
        Assert.Contains("tasks/completed", prompt);
        Assert.Contains("task_status", prompt);
        Assert.Contains("task_list", prompt);
        Assert.Contains("task_read", prompt);
        Assert.Contains("task_create", prompt);
        Assert.Contains("task_select", prompt);
        Assert.Contains("task_update", prompt);
        Assert.Contains("task_postpone", prompt);
        Assert.Contains("task_complete", prompt);
        Assert.Contains("one task selected", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("durable project memory", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("6", prompt);
    }

    [Fact]
    public void BuildTaskCompletionMemoryNote_CapturesGoalCompletionAndProgress()
    {
        var task = new StoredTask(
            Id: "task-1",
            Title: "Ship task memory bridge",
            Goal: "Write durable memory when a task completes.",
            Priority: "high",
            Tags: ["tasks", "memory"],
            CreatedAt: DateTimeOffset.Parse("2026-03-30T20:00:00+00:00"),
            UpdatedAt: DateTimeOffset.Parse("2026-03-30T20:15:00+00:00"),
            Model: "gpt-4.1",
            SessionId: "session-1",
            Status: TaskWorkflowStatus.Completed,
            Selected: false,
            PostponedUntil: null,
            PostponeReason: null,
            ProgressEntries: ["Added task tools.", "Connected completion to memory."],
            NextStep: null,
            HistoryEntries: ["Created task.", "Completed: Task-memory bridge shipped."],
            FilePath: "/tmp/task.md",
            BodyMarkdown: "# Ship task memory bridge");

        var note = CopilotSample.BuildTaskCompletionMemoryNote(task, "Task-memory bridge shipped.");

        Assert.Contains("Ship task memory bridge", note.Title);
        Assert.Contains("Task-memory bridge shipped.", note.Summary);
        Assert.Contains("Write durable memory when a task completes.", note.Details);
        Assert.Contains("Connected completion to memory.", note.Details);
        Assert.Contains("task,completed,tasks,memory", note.TagsCsv);
    }

    [Fact]
    public void StreamingConsoleRenderer_WritesPrefixOnce_ForMultipleDeltas()
    {
        var writer = new StringWriter();
        var renderer = new StreamingConsoleRenderer(writer);

        renderer.WriteAssistantDelta("Hel");
        renderer.WriteAssistantDelta("lo");
        renderer.CompleteAssistantTurn();

        Assert.Equal($"Copilot: Hello{Environment.NewLine}{Environment.NewLine}", writer.ToString());
    }

    [Fact]
    public void StreamingConsoleRenderer_WritesFinalMessage_WhenNoDeltaWasReceived()
    {
        var writer = new StringWriter();
        var renderer = new StreamingConsoleRenderer(writer);

        renderer.WriteAssistantMessage("Hello from final message");
        renderer.CompleteAssistantTurn();

        Assert.Equal($"Copilot: Hello from final message{Environment.NewLine}{Environment.NewLine}", writer.ToString());
    }

    [Fact]
    public void StreamingConsoleRenderer_WritesPlaceholder_WhenNoAssistantContentWasReceived()
    {
        var writer = new StringWriter();
        var renderer = new StreamingConsoleRenderer(writer);

        renderer.CompleteAssistantTurn();

        Assert.Equal($"Copilot: No response received.{Environment.NewLine}{Environment.NewLine}", writer.ToString());
    }

    [Fact]
    public void FormatStartupError_ReturnsHelpfulCliGuidance_WhenCliIsMissing()
    {
        var error = new FileNotFoundException("copilot executable was not found");

        var message = CopilotSample.FormatStartupError(error);

        Assert.Contains("GitHub Copilot CLI is required", message);
        Assert.Contains("install-copilot-cli", message);
    }
}