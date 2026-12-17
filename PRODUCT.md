# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

(Delivered both as a browser UI and wrapped in a Windows desktop shell — WinForms + WebView2. Inferred from repository; not yet confirmed by the user.)

## Users
Engineers and other employees who hold a GitHub Copilot account. They author AI decision profiles, verify them with unit tests, and call them from MCP clients, the CLI, or PowerShell. Running, editing, testing and reviewing history matter about equally (confirmed by user).

## Product Purpose
Decision Studio lets a person design a small AI judgement ("should this command be blocked?", "should this inquiry escalate?") as a declarative profile, see how it flows from input through parallel questions to a threshold gate and a route, and prove it behaves with test cases before agents rely on it.

## Positioning
The same profile file drives the GUI, MCP tools, CLI and unit tests, and runs on the GitHub Copilot SDK `decisions.ask` API with a free offline mock mode for design-time iteration.

## Operating Context
- Long single-user sessions on a Windows desktop: edit profile → Run Decision → read result → adjust threshold/questions → run tests, repeated many times.
- Profiles live as `profiles/**/*.decision.json` + `*.tests.json`; execution history in `history/execution-history.jsonl`.
- Mock vs Live mode is a constant, consequential switch (Live calls Copilot and costs latency).

## Capabilities and Constraints
- Question kinds: boolean, choice, score. Routes evaluated top-down, last is default. Colors: danger / warn / success / info / purple.
- Single run, unit test suites, all-suites run, folder / multi-file batch runs, execution history, MCP / CLI snippets, JSON editing.
- UI copy is Japanese-first; technical terms stay in English (confirmed by user).

## Brand Commitments
- Dark mode is required (user instruction).
- User-supplied reference screenshots (left nav on the shell, a flow canvas as the main card, a right inspector, soft rounded cards, single saturated blue accent, orange for failures) are binding visual references.

## Evidence on Hand
Sample profiles under `profiles/security`, `profiles/engineering`, `profiles/customer-ops`. No customers, metrics, or testimonials exist; none may be invented.

## Product Principles
1. The decision flow is the workspace: input, gate and outcome must be readable at a glance.
2. Every run must be verifiable — time, mode, model and change vs. the previous run are always visible.
3. Mock and Live must never be confused.
4. Editing and verifying stay one keystroke apart.
