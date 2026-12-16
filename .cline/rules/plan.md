# Plan & Git Rules

## PLAN.md layout
- `## Tasks`: one line per task: `- [ ] **[T#] title** -> Ref: ### [T#]`; `## Details`: matching `### [T#] title` spec sections (IDs sequential; titles match across both sections).
- Each Details section holds multiple bite-size `- [ ]` sub-tasks (more bite-size = less context overflow). A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Markers `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time.
- Edit `PLAN.md` with the editor tool (never shell) only for agreed new work, status transitions, or major blockers/decisions; ignore casual chat.
- Single-run meta tasks (rules/doc tweaks, quick confirmations) need no item — the commit message is the record.

## Workflow
1. Read `PLAN.md` at the start of every task.
2. New work: add its Tasks line + Details spec, then commit and push `PLAN.md` before any code change.
3. One item at a time (resume an existing `[-]` first; else mark the next one `[-]` before editing). Follow its spec strictly; if the spec is wrong/incomplete, update that Details section (commit the doc change) instead of improvising.
4. On `dotnet build` + `dotnet test` passing: mark `[x]`, stage changed files by path (never `git add .`), commit with a brief imperative message, push via git MCP tools — the `[x]` update goes in that same commit. Never commit failing code; the item stays `[-]`.
5. Use git MCP tools for all git operations — never shell out to `git`.

## Cleanup (keep PLAN.md small and readable)
- PLAN.md is a working queue, not an archive — the durable record is git history + code. Target ≤ ~150 lines.
- When a group of related tasks is complete (all `[x]`, build+test green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols). Do this in the same commit as the group's final `[x]`.
- Specs reference symbol names, not line numbers — line refs rot as code changes.
- Never prune: environment & conventions, fixed requirements, open task specs, open follow-ups. Prune resolved ones.
