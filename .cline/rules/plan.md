# Plan & Git Rules
- Read `PLAN.md` at the start of a task.
- Edit `PLAN.md` directly (no shell commands) only when new work is agreed upon, a planned item is verified complete, or a major blocker/decision comes up. Ignore casual chat.
- Commit changes to git immediately after completing and verifying a single `PLAN.md` item.
- Never commit if `dotnet build` or `dotnet test` fails. Stage specific files (no `git add .`) with a brief imperative commit message.
