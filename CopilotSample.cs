using System.ComponentModel;
using System.IO;
using GitHub.Copilot.SDK;
using Microsoft.Extensions.AI;

public static class CopilotSample
{
    public const string DefaultModel = "gpt-4.1";
    public const string MemoryFolderName = "memory";
    public const string TaskFolderName = "tasks";
    public const string ChatPrompt = "You (type 'exit' to quit): ";

    public static string HelpText => string.Join(Environment.NewLine, [
        "Available commands:",
        "  /help          Show available chat commands.",
        "  /clear         Clear the terminal.",
        "  /model         Show the current model.",
        "  /model [name]  Start a new chat session with a different model.",
        "  /memory        Show memory status.",
        "  /memory recall <query>  Pull a long-term memory reference back into short-term memory.",
        "  /memory forget <query>  Remove a memory entry from the markdown store.",
        "  /task          Show task status.",
        "  exit           Quit the chat session."
    ]);

    public static string? BuildInitialPrompt(string[] args)
    {
        return args.Length > 0
            ? string.Join(' ', args)
            : null;
    }

    public static string BuildMemorySystemPrompt(int shortMemoryLimit)
    {
        return string.Join(Environment.NewLine, [
            "A markdown memory system is available in the workspace.",
            $"Short-term memory lives in memory/short and keeps up to {shortMemoryLimit} exact-first notes.",
            "Long-term memory lives in memory/long as compact references.",
            "Use memory/long/REGISTER.md as the retrieval map before reading long-term memory files.",
            "Prefer the dedicated memory tools over raw file edits whenever you want to work with memory.",
            "Use memory_status to inspect the current short-term and long-term memory state.",
            "When memory is not already in the active short-term context, use memory_search first to find candidate entries by title, summary, or tags.",
            "Then use memory_read on the returned ids to inspect the exact memory content before deciding what to do next.",
            "Use memory_write to save a durable fact, decision, or follow-up into memory.",
            "Use memory_recall only when a long-term reference should become active short-term context again for the current conversation.",
            "Use memory_forget only after you have confirmed the target memory with memory_search and memory_read.",
            "If you do need to inspect the markdown files directly, preserve the front matter format and follow the RULES.md files in each memory folder.",
            "Do not invent memory. Read existing memory first, and only write memory that should survive across future sessions.",
        ]);
    }

    public static string BuildTaskSystemPrompt(int activeContextLimit)
    {
        return string.Join(Environment.NewLine, [
            "A separate markdown task system is available in the workspace.",
            "Tasks live in tasks/not-started, tasks/in-progress, and tasks/completed.",
            $"At session start, active task context includes up to {activeContextLimit} tasks.",
            "Keep one task selected for active work at a time.",
            "Use task_status to inspect task counts, postponed work, and the currently selected task.",
            "Use task_list to find candidate tasks by status, title, tags, next steps, or progress notes before making changes.",
            "Use task_read on the returned task ids to inspect the exact task goal, progress, history, and postponement metadata.",
            "Use task_create to add a new task when the work is genuinely new and not already tracked.",
            "Use task_select when deciding which task should be the current focus.",
            "Use task_update to record progress and keep the next step current.",
            "Use task_postpone when a task should resume later, with a reason and optional date.",
            "Use task_complete only when the task is done and should move into completed. Newly completed tasks are automatically written into durable project memory.",
            "If you inspect task markdown directly, preserve the front matter schema and keep tasks/REGISTER.md in sync.",
        ]);
    }

    public static TaskCompletionMemoryNote BuildTaskCompletionMemoryNote(StoredTask task, string completionNote)
    {
        var normalizedCompletionNote = NormalizeSingleLine(completionNote, fallback: "Task completed.");
        var title = $"Completed task: {task.Title}";
        var summary = TruncateText($"Completed task '{task.Title}': {normalizedCompletionNote}", 180);
        var recentProgress = task.ProgressEntries.TakeLast(5).ToArray();
        var recentHistory = task.HistoryEntries.TakeLast(5).ToArray();
        var tags = string.Join(",", new[] { "task", "completed" }
            .Concat(task.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)))
            .Distinct(StringComparer.OrdinalIgnoreCase));

        var details = string.Join(Environment.NewLine, [
            $"# Completed Task: {task.Title}",
            string.Empty,
            "## Goal",
            task.Goal,
            string.Empty,
            "## Completion Note",
            normalizedCompletionNote,
            string.Empty,
            "## Priority",
            task.Priority,
            string.Empty,
            "## Recent Progress",
            recentProgress.Length == 0
                ? "_No recorded progress._"
                : string.Join(Environment.NewLine, recentProgress.Select(entry => $"- {entry}")),
            string.Empty,
            "## Recent History",
            recentHistory.Length == 0
                ? "_No recorded history._"
                : string.Join(Environment.NewLine, recentHistory.Select(entry => $"- {entry}")),
        ]);

        return new TaskCompletionMemoryNote(title, summary, details, tags);
    }

    public static bool IsExitCommand(string? input)
    {
        return input?.Trim().ToLowerInvariant() is "exit" or "quit" or "/exit" or "/quit";
    }

    public static bool TryParseCommand(string? input, out ChatCommand command)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith('/'))
        {
            command = ChatCommand.None;
            return false;
        }

        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = parts[0].ToLowerInvariant();
        var argument = parts.Length > 1 ? parts[1] : null;

        command = name switch
        {
            "/help" => new ChatCommand(ChatCommandKind.Help),
            "/clear" => new ChatCommand(ChatCommandKind.Clear),
            "/model" when string.IsNullOrWhiteSpace(argument) => new ChatCommand(ChatCommandKind.ShowModel),
            "/model" => new ChatCommand(ChatCommandKind.SwitchModel, argument),
            "/memory" when string.IsNullOrWhiteSpace(argument) => new ChatCommand(ChatCommandKind.ShowMemory),
            "/memory" when argument.StartsWith("forget ", StringComparison.OrdinalIgnoreCase) =>
                new ChatCommand(ChatCommandKind.ForgetMemory, argument["forget ".Length..].Trim()),
            "/memory" when argument.StartsWith("recall ", StringComparison.OrdinalIgnoreCase) =>
                new ChatCommand(ChatCommandKind.RecallMemory, argument["recall ".Length..].Trim()),
            "/task" when string.IsNullOrWhiteSpace(argument) => new ChatCommand(ChatCommandKind.ShowTasks),
            _ => ChatCommand.None,
        };

        return command.Kind is not ChatCommandKind.None;
    }

    public static string FormatStartupError(Exception exception)
    {
        if (IsMissingCopilotCli(exception))
        {
            return string.Join(Environment.NewLine, [
                "GitHub Copilot CLI is required before this sample can start a session.",
                "Install it first: https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli"
            ]);
        }

        return string.Join(Environment.NewLine, [
            "The Copilot SDK sample could not complete.",
            exception.Message,
            "If this is your first run, make sure the Copilot CLI is installed and authenticated."
        ]);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            await using var client = new CopilotClient();
            await client.StartAsync();

            var workspacePath = Directory.GetCurrentDirectory();
            var memoryStore = new MarkdownMemoryStore(Path.Combine(workspacePath, MemoryFolderName));
            var taskStore = new MarkdownTaskStore(Path.Combine(workspacePath, TaskFolderName));
            await memoryStore.EnsureInitializedAsync();
            await taskStore.EnsureInitializedAsync();

            var renderer = new StreamingConsoleRenderer(Console.Out);
            var currentModel = DefaultModel;
            await using var chatSession = await CreateChatSessionAsync(client, renderer, currentModel, memoryStore, taskStore);

            var memoryStatus = await memoryStore.GetStatusAsync();
            var taskStatus = await taskStore.GetStatusAsync();

            Console.WriteLine("Chat with Copilot. Type 'exit' to quit.");
            Console.WriteLine("Type '/help' for commands.");
            Console.WriteLine($"Memory: {memoryStatus.ShortCount}/{memoryStatus.ShortLimit} short, {memoryStatus.LongCount} long.");
            Console.WriteLine($"Tasks: {taskStatus.NotStartedCount} not-started, {taskStatus.InProgressCount} in-progress, {taskStatus.CompletedCount} completed.");
            Console.WriteLine();

            var initialPrompt = BuildInitialPrompt(args);
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                var assistantResponse = await SendAndPrintReplyAsync(chatSession.Session, initialPrompt, echoPrompt: true);
                await memoryStore.RememberTurnAsync(initialPrompt, assistantResponse, currentModel, chatSession.Session.SessionId);
            }

            while (true)
            {
                Console.Write(ChatPrompt);
                var input = Console.ReadLine();

                if (input is null || IsExitCommand(input))
                {
                    break;
                }

                var prompt = input.Trim();
                if (prompt.Length == 0)
                {
                    continue;
                }

                if (TryParseCommand(prompt, out var command))
                {
                    switch (command.Kind)
                    {
                        case ChatCommandKind.Help:
                            Console.WriteLine(HelpText);
                            Console.WriteLine();
                            break;
                        case ChatCommandKind.Clear:
                            TryClearConsole();
                            break;
                        case ChatCommandKind.ShowModel:
                            Console.WriteLine($"Current model: {currentModel}");
                            Console.WriteLine();
                            break;
                        case ChatCommandKind.ShowMemory:
                            Console.WriteLine(await memoryStore.BuildStatusTextAsync());
                            Console.WriteLine();
                            break;
                        case ChatCommandKind.ShowTasks:
                            Console.WriteLine(await taskStore.BuildStatusTextAsync());
                            Console.WriteLine();
                            break;
                        case ChatCommandKind.SwitchModel:
                        {
                            var nextModel = command.Argument!;
                            if (string.Equals(nextModel, currentModel, StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine($"Already using model: {currentModel}");
                                Console.WriteLine();
                                break;
                            }

                            await using var nextSession = await CreateChatSessionAsync(client, renderer, nextModel, memoryStore, taskStore);
                            await chatSession.ReplaceWithAsync(nextSession);
                            currentModel = nextModel;
                            Console.WriteLine($"Switched to model: {currentModel}");
                            Console.WriteLine();
                            break;
                        }
                        case ChatCommandKind.RecallMemory:
                        {
                            var query = command.Argument;
                            if (string.IsNullOrWhiteSpace(query))
                            {
                                Console.WriteLine("Usage: /memory recall <query>");
                                Console.WriteLine();
                                break;
                            }

                            var recalled = await memoryStore.RecallAsync(query);
                            if (recalled is null)
                            {
                                Console.WriteLine($"No long-term memory matched '{query}'.");
                                Console.WriteLine();
                                break;
                            }

                            await using var nextSession = await CreateChatSessionAsync(client, renderer, currentModel, memoryStore, taskStore);
                            await chatSession.ReplaceWithAsync(nextSession);
                            Console.WriteLine($"Recalled memory: {recalled.Title}");
                            Console.WriteLine("Started a fresh session with the updated short-term memory.");
                            Console.WriteLine();
                            break;
                        }
                        case ChatCommandKind.ForgetMemory:
                        {
                            var query = command.Argument;
                            if (string.IsNullOrWhiteSpace(query))
                            {
                                Console.WriteLine("Usage: /memory forget <query>");
                                Console.WriteLine();
                                break;
                            }

                            var forgotten = await memoryStore.ForgetAsync(query);
                            if (!forgotten.Found)
                            {
                                Console.WriteLine($"No memory matched '{query}'.");
                                Console.WriteLine();
                                break;
                            }

                            await using var nextSession = await CreateChatSessionAsync(client, renderer, currentModel, memoryStore, taskStore);
                            await chatSession.ReplaceWithAsync(nextSession);
                            Console.WriteLine($"Forgot memory: {forgotten.Title}");
                            Console.WriteLine("Started a fresh session with the updated memory state.");
                            Console.WriteLine();
                            break;
                        }
                    }

                    continue;
                }

                var assistantResponse = await SendAndPrintReplyAsync(chatSession.Session, prompt);
                await memoryStore.RememberTurnAsync(prompt, assistantResponse, currentModel, chatSession.Session.SessionId);
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(FormatStartupError(exception));
            return 1;
        }
    }

    private static bool IsMissingCopilotCli(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (current is FileNotFoundException)
            {
                return true;
            }

            if (current.Message.Contains("copilot", StringComparison.OrdinalIgnoreCase) &&
                current.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<ChatSessionScope> CreateChatSessionAsync(
        CopilotClient client,
        StreamingConsoleRenderer renderer,
        string model,
        MarkdownMemoryStore memoryStore,
        MarkdownTaskStore taskStore)
    {
        var currentSessionId = string.Empty;
        var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model = model,
            OnPermissionRequest = PermissionHandler.ApproveAll,
            Streaming = true,
            Tools = [.. CreateMemoryTools(memoryStore, model, () => currentSessionId), .. CreateTaskTools(taskStore, memoryStore, model, () => currentSessionId)],
            SystemMessage = new SystemMessageConfig
            {
                Mode = SystemMessageMode.Append,
                Content = string.Join(
                    Environment.NewLine + Environment.NewLine,
                    [
                        BuildMemorySystemPrompt(memoryStore.ShortMemoryLimit),
                        BuildTaskSystemPrompt(taskStore.ActiveContextLimit),
                    ]),
            },
            Hooks = new SessionHooks
            {
                OnSessionStart = async (_, _) =>
                {
                    var context = CombineContextSections(
                        await memoryStore.BuildShortMemoryContextAsync(),
                        await taskStore.BuildActiveTaskContextAsync());

                    return string.IsNullOrWhiteSpace(context)
                        ? null
                        : new SessionStartHookOutput { AdditionalContext = context };
                },
                OnSessionEnd = (_, _) => Task.FromResult<SessionEndHookOutput?>(new SessionEndHookOutput
                {
                    SessionSummary = "Session used markdown-based memory plus a markdown task workflow.",
                }),
            },
        });

        currentSessionId = session.SessionId;

        var subscription = session.On(evt =>
        {
            switch (evt)
            {
                case AssistantMessageDeltaEvent deltaEvent:
                    renderer.WriteAssistantDelta(deltaEvent.Data.DeltaContent);
                    break;
                case AssistantMessageEvent messageEvent:
                    renderer.WriteAssistantMessage(messageEvent.Data.Content);
                    break;
                case SessionIdleEvent:
                    renderer.CompleteAssistantTurn();
                    break;
                case SessionErrorEvent errorEvent:
                    Console.Error.WriteLine($"Error in session: {errorEvent.Data.Message}");
                    renderer.CompleteAssistantTurn();
                    break;
            }
        });

        return new ChatSessionScope(session, subscription);
    }

    private static string CombineContextSections(params string[] sections)
    {
        return string.Join(
            Environment.NewLine + Environment.NewLine,
            sections.Where(section => !string.IsNullOrWhiteSpace(section)).Select(section => section.Trim()));
    }

    private static List<AIFunction> CreateMemoryTools(MarkdownMemoryStore memoryStore, string model, Func<string?> sessionIdAccessor)
    {
        return
        [
            AIFunctionFactory.Create(
                () => memoryStore.GetStatusAsync(),
                "memory_status",
                "Return the current short-term and long-term memory counts and titles."),
            AIFunctionFactory.Create(
                ([Description("Natural-language query to search memory titles, summaries, and tags.")] string query) =>
                    memoryStore.SearchAsync(query),
                "memory_search",
                "Search markdown memory and return matching memory references with ids."),
            AIFunctionFactory.Create(
                async ([Description("Exact memory id returned from memory_search.")] string memoryId) =>
                {
                    var memory = await memoryStore.GetByIdAsync(memoryId);
                    return memory is null
                        ? new MemoryReadToolResult(false, memoryId, null, null, null, null, null)
                        : new MemoryReadToolResult(true, memory.Id, memory.Title, memory.Summary, memory.Tags, memory.Layer.ToString(), memory.BodyMarkdown);
                },
                "memory_read",
                "Read a specific memory entry by id and return its content and metadata."),
            AIFunctionFactory.Create(
                ([Description("Short title for the durable memory.")] string title,
                 [Description("One-sentence summary of the fact, decision, or follow-up.")] string summary,
                 [Description("Detailed note content to persist as markdown.")] string details,
                 [Description("Comma-separated tags for later retrieval. Use an empty string if none.")] string tags) =>
                    WriteMemoryNoteAsync(memoryStore, model, sessionIdAccessor, title, summary, details, tags),
                "memory_write",
                "Write a durable note into markdown memory so it can be reused in future sessions."),
            AIFunctionFactory.Create(
                async ([Description("Natural-language query to recall a long-term memory into short-term memory.")] string query) =>
                {
                    var memory = await memoryStore.RecallAsync(query);
                    return memory is null
                        ? new MemoryRecallToolResult(false, query, null, null, null, "No long-term memory matched the query.")
                        : new MemoryRecallToolResult(true, query, memory.Id, memory.Title, memory.Summary, "Memory recalled into short-term memory.");
                },
                "memory_recall",
                "Promote a matching long-term memory back into short-term memory and return the recalled note summary."),
            AIFunctionFactory.Create(
                async ([Description("Exact memory id from memory_search, or a unique query to resolve the memory to forget.")] string memoryIdOrQuery) =>
                {
                    var forgotten = await memoryStore.ForgetAsync(memoryIdOrQuery);
                    return new MemoryForgetToolResult(
                        forgotten.Found,
                        forgotten.QueryOrId,
                        forgotten.Title,
                        forgotten.RemovedIds,
                        forgotten.ShortMemoryChanged,
                        forgotten.Found ? "Memory removed from the markdown store." : "No memory matched the request.");
                },
                "memory_forget",
                "Remove a memory entry from the markdown store. Prefer passing exact ids returned by memory_search after confirming the target with memory_read."),
        ];
    }

    private static List<AIFunction> CreateTaskTools(MarkdownTaskStore taskStore, MarkdownMemoryStore memoryStore, string model, Func<string?> sessionIdAccessor)
    {
        return
        [
            AIFunctionFactory.Create(
                () => taskStore.GetStatusAsync(),
                "task_status",
                "Return task counts, the selected task, and the active task context summary."),
            AIFunctionFactory.Create(
                ([Description("Status filter such as active, not-started, in-progress, completed, or all. Use an empty string when no filter is needed.")] string status,
                 [Description("Natural-language query to match task titles, goals, tags, next steps, or progress notes. Use an empty string when no query is needed.")] string query,
                 [Description("Maximum number of tasks to return.")] int maxResults) =>
                    taskStore.ListTasksAsync(status, query, maxResults),
                "task_list",
                "List tasks from the markdown task store. Prefer this before task_read or task mutations so you are operating on the right task."),
            AIFunctionFactory.Create(
                async ([Description("Exact task id returned from task_list.")] string taskId) =>
                {
                    var task = await taskStore.GetByIdAsync(taskId);
                    return task is null
                        ? new TaskReadToolResult(false, taskId, null, null, null, false, null, null, null, null, null, null, null, null, "Task not found.")
                        : new TaskReadToolResult(
                            true,
                            task.Id,
                            task.Title,
                            task.Goal,
                            task.Status.ToString(),
                            task.Selected,
                            task.Priority,
                            task.NextStep,
                            task.Tags,
                            task.PostponedUntil?.ToString("O"),
                            task.PostponeReason,
                            task.ProgressEntries,
                            task.HistoryEntries,
                            task.BodyMarkdown,
                            "Task loaded.");
                },
                "task_read",
                "Read a specific task by id and return its current goal, progress, history, and metadata."),
            AIFunctionFactory.Create(
                ([Description("Short title for the task.")] string title,
                 [Description("Clear goal for the task.")] string goal,
                 [Description("Priority for the task: low, medium, high, or critical.")] string priority,
                 [Description("Comma-separated tags for retrieval. Use an empty string if none.")] string tags) =>
                    CreateTaskAsync(taskStore, model, sessionIdAccessor, title, goal, priority, tags),
                "task_create",
                "Create a new markdown task in the task store when the work is not already tracked."),
            AIFunctionFactory.Create(
                async ([Description("Exact task id from task_list, or a unique task query.")] string taskIdOrQuery) =>
                {
                    var task = await taskStore.SelectTaskAsync(taskIdOrQuery);
                    return ToTaskMutationResult(taskIdOrQuery, task, "Task selected for active work.", "No task matched the request.");
                },
                "task_select",
                "Select the current focus task. Only one task should remain selected at a time."),
            AIFunctionFactory.Create(
                async ([Description("Exact task id from task_list, or a unique task query.")] string taskIdOrQuery,
                       [Description("Concrete progress note to append to the task.")] string progressNote,
                       [Description("Updated next step for the task. Use an empty string to keep the current next step.")] string nextStep) =>
                {
                    var task = await taskStore.UpdateProgressAsync(taskIdOrQuery, progressNote, nextStep);
                    return ToTaskMutationResult(taskIdOrQuery, task, "Task progress updated.", "No task matched the request.");
                },
                "task_update",
                "Append a progress note to a task and keep its next step current."),
            AIFunctionFactory.Create(
                async ([Description("Exact task id from task_list, or a unique task query.")] string taskIdOrQuery,
                       [Description("Reason the task is being postponed.")] string reason,
                       [Description("Optional postponement date in ISO format such as 2026-04-02. Use an empty string if no date is known.")] string postponedUntil) =>
                {
                    var task = await taskStore.PostponeTaskAsync(taskIdOrQuery, reason, postponedUntil);
                    return ToTaskMutationResult(taskIdOrQuery, task, "Task postponed.", "No task matched the request.");
                },
                "task_postpone",
                "Postpone a task, store the reason, and optionally record when it should resume."),
            AIFunctionFactory.Create(
                async ([Description("Exact task id from task_list, or a unique task query.")] string taskIdOrQuery,
                       [Description("Short completion note describing what finished.")] string completionNote) =>
                    CompleteTaskAndRememberAsync(taskStore, memoryStore, model, sessionIdAccessor, taskIdOrQuery, completionNote),
                "task_complete",
                "Mark a task complete and move it into the completed task folder."),
        ];
    }

    private static async Task<MemoryWriteToolResult> WriteMemoryNoteAsync(
        MarkdownMemoryStore memoryStore,
        string model,
        Func<string?> sessionIdAccessor,
        string title,
        string summary,
        string details,
        string tags)
    {
        var memory = await memoryStore.WriteNoteAsync(
            title,
            summary,
            details,
            tags,
            model,
            sessionIdAccessor() ?? string.Empty);

        return new MemoryWriteToolResult(memory.Id, memory.Title, memory.Layer.ToString(), memory.Tags, memory.Summary);
    }

    private static async Task<TaskCreateToolResult> CreateTaskAsync(
        MarkdownTaskStore taskStore,
        string model,
        Func<string?> sessionIdAccessor,
        string title,
        string goal,
        string priority,
        string tags)
    {
        var task = await taskStore.CreateTaskAsync(
            title,
            goal,
            priority,
            tags,
            model,
            sessionIdAccessor() ?? string.Empty);

        return new TaskCreateToolResult(task.Id, task.Title, task.Status.ToString(), task.Selected, task.Priority, task.Tags, task.NextStep);
    }

    public static async Task<TaskMutationToolResult> CompleteTaskAndRememberAsync(
        MarkdownTaskStore taskStore,
        MarkdownMemoryStore memoryStore,
        string model,
        Func<string?> sessionIdAccessor,
        string taskIdOrQuery,
        string completionNote)
    {
        var completion = await taskStore.CompleteTaskWithStateAsync(taskIdOrQuery, completionNote);
        if (completion.Task is null)
        {
            return new TaskMutationToolResult(false, taskIdOrQuery, null, null, null, false, null, null, "No task matched the request.", null, null);
        }

        if (completion.WasCompletedNow)
        {
            var note = BuildTaskCompletionMemoryNote(completion.Task, completionNote);
            var memory = await memoryStore.WriteNoteAsync(
                note.Title,
                note.Summary,
                note.Details,
                note.TagsCsv,
                model,
                sessionIdAccessor() ?? completion.Task.SessionId);

            return new TaskMutationToolResult(
                true,
                taskIdOrQuery,
                completion.Task.Id,
                completion.Task.Title,
                completion.Task.Status.ToString(),
                completion.Task.Selected,
                completion.Task.NextStep,
                completion.Task.PostponedUntil?.ToString("O"),
                "Task completed and saved to durable project memory.",
                memory.Id,
                memory.Title);
        }

        return new TaskMutationToolResult(
            true,
            taskIdOrQuery,
            completion.Task.Id,
            completion.Task.Title,
            completion.Task.Status.ToString(),
            completion.Task.Selected,
            completion.Task.NextStep,
            completion.Task.PostponedUntil?.ToString("O"),
            "Task was already completed. No new durable project memory note was written.",
            null,
            null);
    }

    private static TaskMutationToolResult ToTaskMutationResult(string queryOrId, StoredTask? task, string successMessage, string missingMessage)
    {
        return task is null
            ? new TaskMutationToolResult(false, queryOrId, null, null, null, false, null, null, missingMessage, null, null)
            : new TaskMutationToolResult(true, queryOrId, task.Id, task.Title, task.Status.ToString(), task.Selected, task.NextStep, task.PostponedUntil?.ToString("O"), successMessage, null, null);
    }

    private static string NormalizeSingleLine(string? value, string fallback)
    {
        var normalized = string.Join(' ', (value ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return string.IsNullOrWhiteSpace(normalized) ? fallback : normalized;
    }

    private static string TruncateText(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..(maxLength - 3)].TrimEnd() + "...";
    }

    private static void TryClearConsole()
    {
        if (Console.IsOutputRedirected)
        {
            return;
        }

        Console.Clear();
    }

    private static async Task<string> SendAndPrintReplyAsync(CopilotSession session, string prompt, bool echoPrompt = false)
    {
        if (echoPrompt)
        {
            Console.WriteLine($"> {prompt}");
        }

        var response = await session.SendAndWaitAsync(new MessageOptions
        {
            Prompt = prompt,
        });

        return response?.Data.Content ?? "No response received.";
    }
}

public enum ChatCommandKind
{
    None,
    Help,
    Clear,
    ShowModel,
    SwitchModel,
    ShowMemory,
    ShowTasks,
    RecallMemory,
    ForgetMemory,
}

public readonly record struct ChatCommand(ChatCommandKind Kind, string? Argument = null)
{
    public static ChatCommand None => new(ChatCommandKind.None);
}

public sealed record MemoryReadToolResult(
    bool Found,
    string MemoryId,
    string? Title,
    string? Summary,
    IReadOnlyList<string>? Tags,
    string? Layer,
    string? BodyMarkdown);

public sealed record MemoryWriteToolResult(
    string MemoryId,
    string Title,
    string Layer,
    IReadOnlyList<string> Tags,
    string Summary);

public sealed record MemoryRecallToolResult(
    bool Found,
    string Query,
    string? MemoryId,
    string? Title,
    string? Summary,
    string Message);

public sealed record MemoryForgetToolResult(
    bool Found,
    string QueryOrId,
    string? Title,
    IReadOnlyList<string> RemovedIds,
    bool ShortMemoryChanged,
    string Message);

public sealed record TaskReadToolResult(
    bool Found,
    string TaskId,
    string? Title,
    string? Goal,
    string? Status,
    bool Selected,
    string? Priority,
    string? NextStep,
    IReadOnlyList<string>? Tags,
    string? PostponedUntil,
    string? PostponeReason,
    IReadOnlyList<string>? ProgressEntries,
    IReadOnlyList<string>? HistoryEntries,
    string? BodyMarkdown,
    string Message);

public sealed record TaskCreateToolResult(
    string TaskId,
    string Title,
    string Status,
    bool Selected,
    string Priority,
    IReadOnlyList<string> Tags,
    string? NextStep);

public sealed record TaskMutationToolResult(
    bool Found,
    string QueryOrId,
    string? TaskId,
    string? Title,
    string? Status,
    bool Selected,
    string? NextStep,
    string? PostponedUntil,
    string Message,
    string? MemoryId,
    string? MemoryTitle);

public sealed record TaskCompletionMemoryNote(
    string Title,
    string Summary,
    string Details,
    string TagsCsv);

public sealed class ChatSessionScope(CopilotSession session, IDisposable subscription) : IAsyncDisposable
{
    private CopilotSession? _session = session;
    private IDisposable? _subscription = subscription;

    public CopilotSession Session => _session!;

    public async Task ReplaceWithAsync(ChatSessionScope next)
    {
        var currentSession = _session;
        var currentSubscription = _subscription;

        _session = next._session;
        _subscription = next._subscription;

        next._session = null;
        next._subscription = null;

        currentSubscription?.Dispose();
        if (currentSession is not null)
        {
            await currentSession.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _subscription?.Dispose();
        _subscription = null;

        if (_session is not null)
        {
            await _session.DisposeAsync();
            _session = null;
        }
    }
}

public sealed class StreamingConsoleRenderer(TextWriter writer)
{
    private readonly TextWriter _writer = writer;
    private bool _hasWrittenCurrentTurn;
    private bool _hasWrittenDeltaForCurrentTurn;

    public void WriteAssistantDelta(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        EnsureAssistantPrefix();
        _writer.Write(delta);
        _hasWrittenCurrentTurn = true;
        _hasWrittenDeltaForCurrentTurn = true;
    }

    public void WriteAssistantMessage(string? content)
    {
        if (_hasWrittenDeltaForCurrentTurn || string.IsNullOrEmpty(content))
        {
            return;
        }

        EnsureAssistantPrefix();
        _writer.Write(content);
        _hasWrittenCurrentTurn = true;
    }

    public void CompleteAssistantTurn()
    {
        if (!_hasWrittenCurrentTurn)
        {
            EnsureAssistantPrefix();
            _writer.Write("No response received.");
        }

        _writer.WriteLine();
        _writer.WriteLine();
        _writer.Flush();

        _hasWrittenCurrentTurn = false;
        _hasWrittenDeltaForCurrentTurn = false;
    }

    private void EnsureAssistantPrefix()
    {
        if (_hasWrittenCurrentTurn)
        {
            return;
        }

        _writer.Write("Copilot: ");
        _hasWrittenCurrentTurn = true;
    }
}