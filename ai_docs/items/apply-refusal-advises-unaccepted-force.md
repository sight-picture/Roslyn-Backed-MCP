# apply-refusal-advises-unaccepted-force — Give apply tools a way to act on the force advice, or stop advising it

**row:** `apply-refusal-advises-unaccepted-force` · **pri:** `Medium` · **size:** `S` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs`

## Acceptance

- [ ] Give apply tools a way to act on the force advice, or stop advising it; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P2, L2, pre-existing. Rewording the published message is a release-policy question; an additive parameter is not..
- Plan review 2026-12-25; grep of Host.Stdio found no force parameter.
