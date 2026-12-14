# Plan & Git Rules
- Read `PLAN.md` at the start of every task.
- **Before starting any new task or feature**, break the work into small checkable items (`[ ]`) in `PLAN.md` directly (no shell commands) and commit `PLAN.md` first before modifying any code.
- **Item priority:** Always resume an existing in-progress item (`[-]`) first; only if none exists, mark the next `[ ]` item as `[-]` in `PLAN.md` directly before modifying any code. Only one item may be `[-]` at a time.
- Edit `PLAN.md` directly (no shell commands) only when new work is agreed upon, an item transitions (`[ ]` -> `[-]` -> `[x]`), or a major blocker/decision comes up. Ignore casual chat.
- After `dotnet build` and `dotnet test` pass for that single item, mark it `[x]` in `PLAN.md`, stage specific files (no `git add .`), and commit with a brief imperative message. Never commit if build or tests fail.
