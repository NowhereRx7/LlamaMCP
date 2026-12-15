# Plan & Git Rules

## PLAN.md layout (keep it consistent)
- `## Tasks` holds one line per task: `- [ ] **[T#] title** -> Ref: ### [T#]`; `## Details` holds the matching `### [T#] title` section with its spec. Task IDs are sequential (next = highest existing + 1) and each title matches between the two sections.
- Each `### [T#]` Details section **can and should** contain multiple `- [ ]` sub-task checkboxes — the more bite-size the better, to avoid context overflows. Tick sub-tasks off as they complete; a `[T#]` is only done when all of its sub-tasks are `[x]` (and build+test pass).
- Status markers: `[ ]` todo -> `[-]` in progress -> `[x]` done. At most one `[-]` at a time (applies to both the `## Tasks` lines and Details sub-tasks).
- Edit `PLAN.md` directly with the editor tool (no shell commands), only when new work is agreed upon, an item transitions status, or a major blocker/decision arises. Ignore casual chat.
- Single-run meta tasks (rules/doc tweaks, quick confirmations) need no `PLAN.md` item — a clear commit message is the record.

## Workflow
1. Read `PLAN.md` at the start of every task.
2. Before coding a new task or feature, add its checklist line under `## Tasks` and its `### [T#]` spec under `## Details`, then commit and push `PLAN.md` first — before any code change.
3. Work on exactly one item at a time: resume an existing `[-]` first, or mark the next `[ ]` item `[-]` before editing code. Follow its `### [T#]` spec strictly; if the spec is wrong or incomplete, update that section in `PLAN.md` (commit the doc change) instead of improvising.
4. When `dotnet build` and `dotnet test` pass for the item: mark it `[x]`, stage the specific changed files by path (never `git add .`), commit with a brief imperative message, and push using the `git` MCP tools. One commit per completed `[T#]` — the `[x]` update to `PLAN.md` goes in that same commit.
5. Never commit code if build or tests fail; the item stays `[-]` until they pass.
6. Use the `git` MCP tools for all git operations — never shell out to `git`.
