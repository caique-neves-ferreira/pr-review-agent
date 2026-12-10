# 🤖 PR Review Agent (.NET 10 + Claude + GitHub Actions)

An **automated Pull Request review agent** built with **.NET 10**, **GitHub Actions** and the **Anthropic Claude API**. It validates every Pull Request against **team-defined standards written in Markdown** and can act as a **quality gate** before merging into protected branches.

The agent **does not replace human reviewers**. It gives objective, repeatable and transparent validation of the rules your team already agreed on.

---

## ⚙️ How it works

1. A Pull Request is opened or updated.
2. GitHub Actions runs the agent, which:
   - reads the standards from `docs/pr-standards.md`;
   - fetches the real PR diff from the GitHub API, skipping lockfiles, binaries, migrations and generated code;
   - sends standards + diff to Claude, forcing a **structured tool call** (JSON schema), so there is no fragile parsing of free text;
   - posts **one** review comment on the PR and **updates the same comment** on every new push;
   - fails the check when a **High** severity violation is found.
3. With branch protection, the PR merges only when the agent passes **and** a human approves.

## ✨ Features

- Standards-as-code: rules versioned in Git, per repository
- Real diff analysis, filtered and size-capped (150k chars)
- Structured output via Claude structured outputs (`output_config.format` com JSON Schema)
- Idempotent comment (one per PR, updated in place)
- Retry with backoff on 429 / 5xx / 529
- Clean skip when the API key is missing (e.g. PRs from forks)
- Token usage logged on every run
- Merge blocking on High severity

---

## 🚀 Setup in this repository

1. Create an API key at <https://console.anthropic.com/> → **API Keys**.
2. In GitHub: **Settings → Secrets and variables → Actions → New repository secret**
   - Name: `ANTHROPIC_API_KEY`
   - Secret: your key (`sk-ant-...`)
3. Edit `docs/pr-standards.md` with your rules.

❌ Never commit API keys.

## 🔌 Use it from another repository

No need to copy code. Check this repository out inside the target repo's workflow and run it **from the target repo root**, so it reads the target's own `docs/pr-standards.md`:

```yaml
- uses: actions/checkout@v4
- uses: actions/checkout@v4
  with:
    repository: caique-neves-ferreira/pr-review-agent
    ref: <commit-sha>          # pin a version
    path: .pr-review-agent
- uses: actions/setup-dotnet@v4
  with:
    dotnet-version: '10.0.x'
- env:
    ANTHROPIC_API_KEY: ${{ secrets.ANTHROPIC_API_KEY }}
    GITHUB_TOKEN: ${{ secrets.GITHUB_TOKEN }}
  run: dotnet run --project .pr-review-agent/tools/PrReview.Agent -c Release
```

The job needs `permissions: pull-requests: write`.

## 🧠 Writing good standards

Good rules can be **checked by looking at the diff**; subjective rules produce noise. Put the severity next to each rule or group, and the agent uses it:

```md
## Architecture (High)
- No business logic in controllers
- Domain must not depend on Infrastructure

## Async (Medium)
- Forbidden: .Result, .Wait()
- Public async methods must receive CancellationToken
```

## 🔑 Environment variables

| Variable | Required | Description |
|---|---|---|
| `ANTHROPIC_API_KEY` | yes | Claude API key (GitHub Secret). Missing → review skipped with a warning |
| `GITHUB_TOKEN` | yes | Provided by GitHub Actions |
| `GITHUB_REPOSITORY`, `GITHUB_EVENT_PATH` | yes | Provided by GitHub Actions |
| `ANTHROPIC_MODEL` | no | Default `claude-sonnet-5-5`; use `claude-haiku-5-5` to cut cost |
| `PR_STANDARDS_PATH` | no | Default `docs/pr-standards.md` |

## 🧪 Run locally

```powershell
$env:ANTHROPIC_API_KEY="sk-ant-xxx"
$env:GITHUB_TOKEN="ghp_xxx"
$env:GITHUB_REPOSITORY="owner/repo"
$env:GITHUB_EVENT_PATH="event.json"   # {"pull_request":{"number":1}}

dotnet run --project tools/PrReview.Agent
```

## 🔐 Merge control

Branch protection on `main`: require a PR, require status checks (**PR Review Agent**), require one approval, disable bypass.

## 🧩 Roadmap

- Inline review comments anchored to the changed line (`pulls/{n}/reviews`)
- Different standards per folder
- Evaluation set: known PRs with expected verdicts, to measure false positives
- Cost per PR in the comment

## 📄 License

MIT
