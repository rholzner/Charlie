# Copilot SDK Playground

Minimal C# console app for testing the GitHub Copilot SDK.

Current setup:

- .NET 8 console application
- `GitHub.Copilot.SDK` package installed
- Minimal `CopilotClient` chat loop that keeps a session open and streams Copilot replies as they are generated
- Summary-first markdown memory with short-term exact notes and long-term reference notes
- Separate markdown task workflow with not-started, in-progress, and completed task states
- xUnit test project for the sample's prompt and startup-error behavior

## Prerequisites

- .NET SDK 8.0 or later
- GitHub Copilot CLI installed and authenticated to run a real session

## Build

```bash
dotnet build CopilotSdkPlayground.sln
```

## Test

```bash
dotnet test CopilotSdkPlayground.sln
```

## Run

```bash
dotnet run
```

The app starts an interactive chat session and keeps prompting until you type `exit`, `quit`, `/exit`, or `/quit`.
Copilot replies are streamed token-by-token in the terminal.

Available commands:

- `/help` shows the available chat commands
- `/clear` clears the terminal
- `/model` shows the current model
- `/model <name>` starts a new chat session with a different model
- `/memory` shows short-term and long-term memory status
- `/memory recall <query>` pulls a long-term reference back into short-term memory and starts a fresh session with the updated memory
- `/memory forget <query>` removes a matching memory from the markdown memory store and starts a fresh session
- `/task` shows task counts, the selected task, and active task context status

## Memory

The app stores memory as markdown files under [memory](memory):

- [memory/short](memory/short) holds exact-first short-term memories
- [memory/long](memory/long) holds compact long-term references
- [memory/long/REGISTER.md](memory/long/REGISTER.md) is the retrieval map for long-term memory

The assistant receives this memory in two ways:

- short-term memory is injected at session start as additional context
- a system prompt explains the memory layout and tells the model to prefer dedicated memory tools for memory work

The session now exposes dedicated memory tools to the model:

- `memory_status` to inspect current memory state
- `memory_search` to find relevant memories
- `memory_read` to load a memory entry by id
- `memory_write` to persist a durable memory note
- `memory_recall` to promote a long-term memory back into short-term memory
- `memory_forget` to remove a memory entry from storage

The model is instructed to prefer `memory_search` and `memory_read` before `memory_recall`, so recall is used only when a long-term reference should become active short-term context again.

Rules:

- Short-term memory starts with a limit of `12` active items
- When short-term memory exceeds the limit, the oldest short-term memory is archived into long-term memory
- Long-term memory keeps summaries, tags, and recall metadata instead of the full exact turn
- Short-term memory is injected into each new session at startup so the chat does not begin from scratch

## Tasks

The app tracks work items separately from memory under `tasks/`:

- `tasks/not-started` stores tasks that have not started yet
- `tasks/in-progress` stores active tasks
- `tasks/completed` stores finished tasks
- `tasks/REGISTER.md` is the task register across all statuses
- `tasks/RULES.md` documents the workflow rules the store enforces

The assistant receives task context in two ways:

- active task context is injected at session start so the current focus is visible immediately
- a task-specific system prompt explains the task layout and tells the model to use the task tools instead of guessing state

The session exposes these task tools to the model:

- `task_status` to inspect counts, postponed work, and the selected task
- `task_list` to find tasks by status, title, tags, next steps, or progress notes
- `task_read` to inspect a specific task by id
- `task_create` to create a new tracked task
- `task_select` to choose the single current focus task
- `task_update` to append progress and update the next step
- `task_postpone` to postpone work with a reason and optional date
- `task_complete` to move a task into completed and write one durable completion note into memory

Task rules:

- tasks are separate from conversational memory
- only one task should be selected at a time
- postponing a task records metadata instead of deleting the task
- the first completion writes a durable project memory note so finished work can be recalled later
- startup context includes only a limited number of active tasks so the prompt stays compact

Each task markdown file uses front matter plus a readable body. The current schema is:

```md
---
id: 20260330-210000-abc123
title: Build task workflow
goal: Add markdown-backed task tracking.
status: InProgress
priority: high
selected: true
createdAt: 2026-03-30T21:00:00.0000000+00:00
updatedAt: 2026-03-30T21:10:00.0000000+00:00
model: gpt-4.1
sessionId: session-123
tags: tasks,workflow
postponedUntil:
postponeReason:
nextStep: Update the README.
progressEntries: ["Added the task store."]
historyEntries: ["Created task.","Selected for active work."]
---

# Build task workflow

## Goal
Add markdown-backed task tracking.

## Status
- Workflow state: in-progress
- Selected: yes
- Priority: high

## Next Step
Update the README.

## Progress
- Added the task store.

## History
- Created task.
- Selected for active work.
```

If you pass command-line arguments, they are sent as the first prompt before the chat loop continues:

```bash
dotnet run -- "Say hello from the C# sample"
```

## Debug

Use the `Debug Copilot Sample` launch configuration in VS Code.

## Notes

- If the Copilot CLI is missing, the sample prints the install link instead of crashing silently.
- If the CLI is installed but not authenticated, the SDK will return a startup error until you sign in.