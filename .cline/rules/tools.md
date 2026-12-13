# Tool Rules
- Always use `read_files` and `search_codebase` instead of `run_commands` when inspecting workspace files or directories.
- Reserve `run_commands` strictly for `dotnet build`, `dotnet test`, `dotnet publish`, and `git` commands.
