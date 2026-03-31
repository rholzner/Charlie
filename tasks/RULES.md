# Task System Rules

- Tasks are stored separately from conversational memory.
- Use `tasks/not-started`, `tasks/in-progress`, and `tasks/completed` to reflect the current workflow state.
- Keep at most one task selected for active work at a time.
- Use postponement metadata instead of deleting tasks that should resume later.
- Active task context should stay concise and include at most 6 tasks at session start.
- Every task must remain listed in `tasks/REGISTER.md`.
