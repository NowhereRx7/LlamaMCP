# CRITICAL: Tool Policy
NEVER call `run_commands` to read, search, list, create, or edit workspace files or directories.
- Use `read_files`, `search_codebase`, and `editor` for all file and directory tasks.
- Call `run_commands` ONLY for `dotnet build`, `dotnet test`, `dotnet publish`, and `git` commands.
