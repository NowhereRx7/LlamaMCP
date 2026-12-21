# CRITICAL: Tool Policy
NEVER call `execute_command` when another tool or combination of tools will complete the task.
- Use `read_file`, `search_files`, `list_files`, `write_to_file`, and `apply_diff` for all file and directory tasks.
- Unbounded `read_file` calls are capped (~2000 lines per read); use ranged reads (`offset`/`limit`) for larger files.
- Use the MCP `git_*` tools (`git_status`, `git_diff`, `git_log`, `git_show`, `git_add`, `git_commit`, `git_push`, `git_switch`, `git_branch`, `git_tag`, ...) for ALL git operations — never shell out to `git` via `execute_command`.
- `execute_command` is reserved for tasks with no dedicated tool: building (`dotnet build`), testing (`dotnet test`), and running the app.
- Self-check before every `execute_command` call: "is there a dedicated tool for this?" If yes, use it.
