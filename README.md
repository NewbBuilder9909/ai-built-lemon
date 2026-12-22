# AI Lemon: building a delivery-management platform with AI coding agents

A multi-tenant delivery and programme management application, built in 35 days by one delivery professional directing AI coding agents, then stopped on the evidence. Kept as a case study in AI-assisted delivery.

**Status:** not in active development; maintained as a portfolio piece. Build green as of December 2026.

## See it

[![Delivery evidence check: the weekly review asks whether this period's delivery report can be trusted, and lists each project's readiness.](docs/media/ai-lemon-walkthrough-poster.png)](docs/media/ai-lemon-walkthrough.mp4)

**Walkthrough video (2 min 48 s, captioned, no sound):** [docs/media/ai-lemon-walkthrough.mp4](docs/media/ai-lemon-walkthrough.mp4)

The screenshots and video were captured from the application running locally, signed in as the administrator of the fictional Northstar Digital agency ([docs/demo-data.md](docs/demo-data.md)).

![Programmes overview showing overdue milestones, blocked work items, a person booked beyond contracted hours and unmatched time.](docs/media/programmes.png)

*Programmes: the items that need attention across every client programme, with a link to the evidence check.*

![Delivery evidence check rating the period "Use with caveats", with each project's readiness listed beside it.](docs/media/evidence-check.png)

*Delivery evidence check: whether this period's delivery report can be trusted, project by project, with the gaps behind the verdict.*

![RAID register listing risks by project with severity and status.](docs/media/raid-register.png)

*RAID register: risks and issues by project, with severity and status.*

![Commercial position listing four contracts with model, status, ceiling, cost to date and margin.](docs/media/contracts.png)

*Contracts: cost and margin for each contract, visible to administrators only.*

![Skills coverage table showing skills with only one reviewed person and no reviewed backup.](docs/media/skills-coverage.png)

*Skills coverage: where only one reviewed person holds a skill, shown as the organisation's exposure rather than a judgement of anyone.*

## What I did

I'm a technical project manager, not a professional developer. On this project I acted as product owner and delivery lead: I set the direction, wrote and refined the briefs, split work across agents, reviewed pull requests and decided what shipped. The code was written mainly by Claude through Claude Code, with some GitHub Copilot and OpenAI Codex.

The build ran from 29 August to 2 October 2026. The original private repository recorded 262 commits; this public copy is a snapshot published on 2 October 2026, with later maintenance on top.

## The problem it explored

Delivery leads spend time assembling status reports from tools such as Jira, ClickUp and timesheet systems, and then have to judge whether those reports can be trusted. The project set out to pull that data into one place, check it, and show the evidence behind each figure.

## What was built

A working Umbraco 18 / .NET 10 / SQL Server web application with:

- **Multi-tenant SaaS foundations:** organisations with a lifecycle (trial, active, suspended, archived), plans and feature entitlements, and a Platform Admin console.
- **Programme Ops:** sync and file import from ClickUp, Hub Planner, Jira and Tempo through raw, cleaned and reporting layers, plus a delivery evidence check that rates how well-supported a report is and links each finding to its source records.
- **Staff operations:** role-based access, leave requests and approvals, admin-only cost rates, two-factor sign-in, and GDPR export and erasure.
- **Contracts and invoicing:** contract terms, a value-versus-cost burn-down, margin roll-up and invoice documents.
- **Skills matrix:** a reviewed skills record fed by GitHub and Azure DevOps evidence.
- **Executive review:** a multi-market view for senior stakeholders.

There is also [Patchwork](TestScenarios/Patchwork/README.md), a fictional programme across five organisations, exported in the native formats of Jira, Tempo, ClickUp, monday.com, Harvest and Hub Planner, with an answer key of planted problems.

## How I delivered it

**Iterative cycles with a single plan.** Work moved in short increments, each landing through a pull request. [docs/direction.md](docs/direction.md) was kept as the one current plan; dated reviews were archived once their decisions had been folded in. [docs/parallel-agent-working.md](docs/parallel-agent-working.md) sets the rules for running several agents at once: separate worktrees and test databases, and one owner per shared file.

**Directing the agents.** [CLAUDE.md](CLAUDE.md), about 5,500 words, is the instruction set the agents worked under: architecture, domain rules, commands and delivery rules such as "main moves only through a pull request with green CI".

**Tests as specification.** Architecture rules are enforced as tests in [`ProgrammePulse.Tests/Architecture`](ProgrammePulse.Tests/Architecture), so a change that breaks them fails the build:

- every SQL statement that filters or changes data must carry the tenant, unless it is listed with a reason;
- every `/staffops` action must declare its permission gate, and a snapshot of every route records its verb, required capabilities, tenant scope and antiforgery check;
- feature areas may depend on each other in one direction only;
- reporting services can only take the read half of the programme repository.

A [persona harness](ProgrammePulse.Tests/Personas) signs in as each role over real HTTP and checks both what it can reach and that cost data never appears in pages shown to roles without permission to see it.

**CI and security.** The [CI workflow](.github/workflows/ci.yml) compiles the Razor views, builds, runs unit tests and then integration tests against a disposable SQL Server, audits NuGet packages for known vulnerabilities, and runs a gitleaks secret scan over the full history. Secrets stay in .NET user secrets locally, and a production configuration guard refuses to start with development settings.

**Scale at publication.** As recorded in [READ-ME-FIRST.md](READ-ME-FIRST.md):

| | |
|---|---|
| Time | 35 days |
| Application code | about 58,000 lines of C#, plus 121 Razor views |
| Test code | about 41,000 lines |
| Documentation | 69 documents, about 125,000 words |
| Strategy and go-to-market reviews | 13, all written by AI agents |

On 16 December 2026 I restored the build, which had broken on a dependency version clash, and patched vulnerable packages ([PR #25](https://github.com/NewbBuilder9909/ai-built-lemon/pull/25)). CI on `main` now passes with 1,799 unit tests and 442 integration and persona tests, none failing.

## Validation and the decision to stop

The engineering held up; the demand did not. By the time the product was stopped:

- no conversation with a potential buyer had taken place, while 13 AI-written strategy reviews had been produced;
- the competitive analysis missed the obvious substitute: the AI assistants built into the delivery tools themselves, such as Atlassian's Rovo, which is included with paid Jira plans;
- I was the first real user, on day 33, and found 19 menu items, no search and no way to reset a password.

I published the project with an honest post-mortem, [READ-ME-FIRST.md](READ-ME-FIRST.md). In October I briefly reopened it for validation only. That produced a narrower niche (independently checking delivery figures reported by several suppliers, each working in a different tool), a [no-demo interview script](docs/validation/interview-script.md), a [benchmark scorecard](docs/validation/rovo-benchmark-scorecard.md) against in-tool AI assistants, an [outreach tracker](docs/validation/outreach-tracker.md) and a written stop rule ([docs/direction.md](docs/direction.md)). The commercial documents in [docs/commercial](docs/commercial) belong to that validation exercise. The interviews were never held, and the stop rule stands: without evidence of demand, the project stays stopped.

The lesson I took from it is a delivery one: judge a project by evidence of value, not by how much has been built.

## What I'd do differently

- Talk to five people who would pay before writing any code, and have them describe the problem in their own words.
- Put one screen in front of one real user in the first week.
- Measure users and money, not passing tests and documents.
- Give the AI a sceptic's job as well as a builder's: before each new area, ask who has asked for it and argue the case for stopping.
- List competitors from the buyer's desk, including the AI tools they already have.
- Keep one page of strategy current instead of writing new reviews.

## Tech stack

Umbraco 18, .NET 10, ASP.NET Core, SQL Server, NPoco migrations, Razor views (no JavaScript framework), xUnit, GitHub Actions, gitleaks, Dependabot.

## Running it locally

You need the .NET 10 SDK and a local SQL Server or LocalDB instance. The development connection string names a LocalDB instance called `GardnerDB`; change it to your own, for example `(localdb)\MSSQLLocalDB`, in `appsettings.Development.json` and `ProgrammePulse.Tests/Integration/ProgrammePulseWebApplicationFactory.cs`.

```bash
dotnet restore
dotnet build
dotnet run      # the site
dotnet test     # unit tests, plus database tests when SQL Server is reachable
```

Optional modules start switched off and are switched on by an Admin in Settings, then Modules. Load demo data only into a scratch database ([docs/demo-data.md](docs/demo-data.md)). Local secrets, health endpoints and deployment checks are in [docs/original-readme.md](docs/original-readme.md), and test filters are in [CLAUDE.md](CLAUDE.md); the development environment is described in [docs/dev-environment.md](docs/dev-environment.md).

## Further reading

- [READ-ME-FIRST.md](READ-ME-FIRST.md): the post-mortem, and which parts are worth reusing.
- [CLAUDE.md](CLAUDE.md): how the AI agents were directed.
- [docs/README.md](docs/README.md): map of the documentation.
- [docs/original-readme.md](docs/original-readme.md): the previous README.

Licence: [MIT](LICENSE). Provided as is.

John Gardner, December 2026
