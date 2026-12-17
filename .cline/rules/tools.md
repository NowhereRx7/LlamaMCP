# CRITICAL: Tool Policy
NEVER call `run_commands` when another tool or combination of tools will complete the task.
- Use `read_files`, `search_codebase`, and `editor` for all file and directory tasks.
- Unbounded `read_files` calls are capped (~2000 lines / ~47k chars per read); use ranged reads (`start_line`/`end_line`) for larger files.
- Use the `git_*` tools (`git_status`, `git_diff`, `git_log`, `git_show`, `git_add`, `git_commit`, `git_push`, `git_switch`, `git_branch`, `git_tag`, ...) for ALL git operations — never shell out to `git` via `run_commands`.
- `run_commands` is reserved for tasks with no dedicated tool: building (`dotnet build`), testing (`dotnet test`), and running the app.
- Self-check before every `run_commands` call: "is there a dedicated tool for this?" If yes, use it.
