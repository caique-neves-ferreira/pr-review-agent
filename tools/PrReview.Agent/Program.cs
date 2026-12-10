using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

// =====================
// SETUP
// =====================
using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
}));
var log = loggerFactory.CreateLogger("PrReview");

// Mostra o motivo da falha como anotação no check do PR, não só no log.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    Console.WriteLine($"::error title=PR review agent::{(e.ExceptionObject as Exception)?.Message.ReplaceLineEndings(" ")}");

using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = cts.Token;

const string CommentMarker = "<!-- pr-review-agent -->";
const int MaxDiffChars = 150_000;

var anthropicKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (string.IsNullOrWhiteSpace(anthropicKey))
{
    // Ex.: PR vindo de fork, onde os secrets não são expostos. Sai limpo.
    Console.WriteLine("::warning::ANTHROPIC_API_KEY not set; skipping PR review.");
    return 0;
}

var githubToken = Required("GITHUB_TOKEN");
var repo = Required("GITHUB_REPOSITORY");
var eventPath = Required("GITHUB_EVENT_PATH");
var model = Environment.GetEnvironmentVariable("ANTHROPIC_MODEL") is { Length: > 0 } m ? m : "claude-sonnet-5-5";
var standardsPath = Environment.GetEnvironmentVariable("PR_STANDARDS_PATH") is { Length: > 0 } p ? p : "docs/pr-standards.md";

var standards = await File.ReadAllTextAsync(standardsPath, ct);

using var eventDoc = JsonDocument.Parse(await File.ReadAllTextAsync(eventPath, ct));
var prNumber = eventDoc.RootElement.GetProperty("pull_request").GetProperty("number").GetInt32();

using var github = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
github.DefaultRequestHeaders.UserAgent.ParseAdd("pr-review-agent");
github.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", githubToken);
github.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

using var anthropic = new HttpClient { BaseAddress = new Uri("https://api.anthropic.com/"), Timeout = TimeSpan.FromMinutes(3) };
anthropic.DefaultRequestHeaders.Add("x-api-key", anthropicKey);
anthropic.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");

// =====================
// DIFF
// =====================
var rawDiff = await SendWithRetryAsync(github, () =>
{
    var req = new HttpRequestMessage(HttpMethod.Get, $"repos/{repo}/pulls/{prNumber}");
    req.Headers.Accept.ParseAdd("application/vnd.github.v3.diff");
    return req;
}, log, ct);

var (diff, skippedFiles, truncated) = FilterDiff(rawDiff, MaxDiffChars);
log.LogInformation("PR #{Pr}: diff {Raw} chars, {Used} sent, {Skipped} files skipped, truncated={Truncated}",
    prNumber, rawDiff.Length, diff.Length, skippedFiles.Count, truncated);

if (diff.Trim().Length == 0)
{
    await UpsertCommentAsync(github, repo, prNumber,
        $"{CommentMarker}\n## 🤖 Automated PR Review\n\nNo reviewable changes (only lockfiles, binaries or generated files).",
        log, ct);
    return 0;
}

// =====================
// REVIEW (Claude, saída estruturada via structured outputs)
// =====================
var reviewSchema = JsonNode.Parse("""
{
  "type": "object",
  "properties": {
    "summary": { "type": "string", "description": "2-4 sentence overall assessment" },
    "violations": {
      "type": "array",
      "items": {
        "type": "object",
        "properties": {
          "file": { "type": "string" },
          "line": { "type": "integer", "description": "Line in the new file, if known" },
          "rule": { "type": "string", "description": "The standard that was violated, quoted from the standards" },
          "severity": { "type": "string", "enum": ["Low", "Medium", "High"] },
          "reason": { "type": "string" },
          "suggestion": { "type": "string" }
        },
        "required": ["file", "rule", "severity", "reason", "suggestion"],
        "additionalProperties": false
      }
    }
  },
  "required": ["summary", "violations"],
  "additionalProperties": false
}
""")!;

var system = """
You are a senior software architect reviewing a GitHub Pull Request.
Judge the diff ONLY against the team standards provided. Do not invent rules.
Report a violation only when the diff itself shows it; if unsure, leave it out.
Use the severity written next to each rule in the standards when present.
Write the summary and reasons in the same language as the standards.
""";

var userContent = new StringBuilder()
    .AppendLine("<standards>").AppendLine(standards).AppendLine("</standards>")
    .AppendLine()
    .AppendLine("<diff>").AppendLine(diff).AppendLine("</diff>");
if (truncated)
    userContent.AppendLine("\nNote: the diff was truncated; review only what is shown.");

var body = new JsonObject
{
    ["model"] = model,
    ["max_tokens"] = 4096,
    ["system"] = system,
    // Structured outputs: a resposta vem como JSON validado contra o schema.
    // (tool_choice forçado não é aceito pelos modelos atuais.)
    ["output_config"] = new JsonObject
    {
        ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = reviewSchema },
    },
    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = userContent.ToString() }),
};

var aiJson = await SendWithRetryAsync(anthropic, () => new HttpRequestMessage(HttpMethod.Post, "v1/messages")
{
    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
}, log, ct);

using var aiDoc = JsonDocument.Parse(aiJson);
var stopReason = aiDoc.RootElement.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : null;
if (stopReason is "max_tokens" or "refusal")
    throw new InvalidOperationException($"Model stopped before finishing the review (stop_reason={stopReason}).");
var reviewText = aiDoc.RootElement.GetProperty("content").EnumerateArray()
    .Where(c => c.GetProperty("type").GetString() == "text")
    .Select(c => c.GetProperty("text").GetString())
    .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
    ?? throw new InvalidOperationException("Model returned no review text.");
using var reviewDoc = JsonDocument.Parse(reviewText);
var input = reviewDoc.RootElement;

if (aiDoc.RootElement.TryGetProperty("usage", out var usage))
    log.LogInformation("Tokens: input={In} output={Out} model={Model}",
        usage.GetProperty("input_tokens").GetInt32(), usage.GetProperty("output_tokens").GetInt32(), model);

// =====================
// COMMENT
// =====================
var (markdown, hasHigh) = BuildComment(input, skippedFiles, truncated, model);
await UpsertCommentAsync(github, repo, prNumber, markdown, log, ct);

if (hasHigh)
{
    log.LogWarning("High severity violations found. Failing the check.");
    return 1;
}
return 0;

// =====================
// HELPERS
// =====================
static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} not set");

static async Task<string> SendWithRetryAsync(HttpClient http, Func<HttpRequestMessage> factory, ILogger log, CancellationToken ct)
{
    const int maxAttempts = 4;
    for (var attempt = 1; ; attempt++)
    {
        using var req = factory();
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode)
            return text;

        var status = (int)resp.StatusCode;
        var transient = resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                        || status >= 500; // inclui 529 (overloaded) da Anthropic
        if (!transient || attempt == maxAttempts)
            throw new HttpRequestException($"{req.Method} {req.RequestUri} failed: {status} {text}");

        var delay = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
        log.LogWarning("HTTP {Status} on attempt {Attempt}; retrying in {Delay}s", status, attempt, delay.TotalSeconds);
        await Task.Delay(delay, ct);
    }
}

static (string Diff, List<string> Skipped, bool Truncated) FilterDiff(string raw, int maxChars)
{
    string[] skipSuffixes =
    [
        ".lock", "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "packages.lock.json",
        ".png", ".jpg", ".jpeg", ".gif", ".ico", ".pdf", ".zip", ".dll", ".exe", ".snap",
        ".min.js", ".min.css", ".Designer.cs",
    ];
    var skipped = new List<string>();
    var kept = new StringBuilder();

    foreach (var chunk in raw.Split("diff --git ", StringSplitOptions.RemoveEmptyEntries))
    {
        var header = chunk[..Math.Max(0, chunk.IndexOf('\n'))];
        var path = header.Split(" b/").LastOrDefault()?.Trim() ?? header;
        var isMigration = path.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase);
        if (isMigration || skipSuffixes.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            || chunk.Contains("\nBinary files "))
        {
            skipped.Add(path);
            continue;
        }
        kept.Append("diff --git ").Append(chunk);
    }

    var diff = kept.ToString();
    return diff.Length > maxChars ? (diff[..maxChars], skipped, true) : (diff, skipped, false);
}

static (string Markdown, bool HasHigh) BuildComment(JsonElement input, List<string> skipped, bool truncated, string model)
{
    var sb = new StringBuilder();
    sb.AppendLine(CommentMarker);
    sb.AppendLine("## 🤖 Automated PR Review");
    sb.AppendLine();
    sb.AppendLine($"**Summary:** {input.GetProperty("summary").GetString()}");
    sb.AppendLine();

    var hasHigh = false;
    var violations = input.TryGetProperty("violations", out var v) ? v : default;
    if (violations.ValueKind != JsonValueKind.Array || violations.GetArrayLength() == 0)
    {
        sb.AppendLine("✅ No violations found.");
    }
    else
    {
        sb.AppendLine("| Severity | File | Rule | Reason | Suggestion |");
        sb.AppendLine("|---|---|---|---|---|");
        var ordered = violations.EnumerateArray()
            .OrderBy(x => x.GetProperty("severity").GetString() switch { "High" => 0, "Medium" => 1, _ => 2 });
        foreach (var x in ordered)
        {
            var severity = x.GetProperty("severity").GetString() ?? "Low";
            hasHigh |= severity.Equals("High", StringComparison.OrdinalIgnoreCase);
            var file = x.GetProperty("file").GetString();
            if (x.TryGetProperty("line", out var line) && line.ValueKind == JsonValueKind.Number)
                file += $":{line.GetInt32()}";
            var icon = severity switch { "High" => "🔴", "Medium" => "🟠", _ => "🟡" };
            sb.AppendLine($"| {icon} {severity} | `{Cell(file)}` | {Cell(x.GetProperty("rule").GetString())} | " +
                          $"{Cell(x.GetProperty("reason").GetString())} | {Cell(x.GetProperty("suggestion").GetString())} |");
        }
    }

    sb.AppendLine();
    if (skipped.Count > 0)
        sb.AppendLine($"<sub>Skipped {skipped.Count} file(s): lockfiles, binaries, migrations or generated code.</sub><br>");
    if (truncated)
        sb.AppendLine("<sub>⚠️ Diff truncated: only the first part was reviewed.</sub><br>");
    sb.AppendLine($"<sub>Model: {model}. This comment is updated on every push.</sub>");
    return (sb.ToString(), hasHigh);

    static string Cell(string? s) => (s ?? "").Replace("|", "\\|").ReplaceLineEndings(" ");
}

static async Task UpsertCommentAsync(HttpClient github, string repo, int pr, string body, ILogger log, CancellationToken ct)
{
    var payload = new JsonObject { ["body"] = body }.ToJsonString();
    long? existingId = null;

    for (var page = 1; existingId is null; page++)
    {
        var json = await SendWithRetryAsync(github,
            () => new HttpRequestMessage(HttpMethod.Get, $"repos/{repo}/issues/{pr}/comments?per_page=100&page={page}"), log, ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.GetArrayLength() == 0)
            break;
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            if (c.GetProperty("body").GetString()?.Contains(CommentMarker) == true)
            {
                existingId = c.GetProperty("id").GetInt64();
                break;
            }
        }
    }

    if (existingId is { } id)
    {
        await SendWithRetryAsync(github, () => new HttpRequestMessage(HttpMethod.Patch, $"repos/{repo}/issues/comments/{id}")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        }, log, ct);
        log.LogInformation("Updated review comment {Id}", id);
    }
    else
    {
        await SendWithRetryAsync(github, () => new HttpRequestMessage(HttpMethod.Post, $"repos/{repo}/issues/{pr}/comments")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        }, log, ct);
        log.LogInformation("Posted review comment");
    }
}
