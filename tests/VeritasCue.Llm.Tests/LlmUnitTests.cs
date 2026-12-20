using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Llm.Tests;

public sealed class LlmUnitTests
{
    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    [Fact]
    public async Task OllamaClient_SendsThinkFalse_AndParsesValidChatJson()
    {
        string? capturedBody = null;
        string? capturedPath = null;

        var handler = new FakeHttpHandler((req, body) =>
        {
            capturedPath = req.RequestUri?.AbsolutePath;
            capturedBody = body;
            string reply = JsonSerializer.Serialize(new
            {
                message = new
                {
                    role = "assistant",
                    content = """{"cues":[]}""",
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Model = "qwen3.5:9b", Think = false, NumCtx = 8192, Temperature = 0.0 };
        var client = new OllamaClient(http, opts, NoDelay);

        string json = await client.CompleteJsonAsync("sys", "usr", """{"type":"object"}""");

        json.Should().Be("""{"cues":[]}""");
        capturedPath.Should().Be("/api/chat");
        capturedBody.Should().NotBeNull();

        using JsonDocument sent = JsonDocument.Parse(capturedBody!);
        sent.RootElement.GetProperty("think").GetBoolean().Should().BeFalse("Qwen3/3.5 MUST receive think=false");
        sent.RootElement.GetProperty("stream").GetBoolean().Should().BeFalse();
        sent.RootElement.GetProperty("model").GetString().Should().Be("qwen3.5:9b");
        sent.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32().Should().Be(8192);
    }

    [Fact]
    public async Task OpenAiCompatibleClient_SendsJsonSchemaFormat_AndParsesContent()
    {
        string? capturedBody = null;
        string? capturedAuth = null;

        var handler = new FakeHttpHandler((req, body) =>
        {
            capturedBody = body;
            capturedAuth = req.Headers.Authorization?.ToString();
            string reply = """{"choices":[{"message":{"content":"{\"cues\":[]}"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Provider = "openai", Endpoint = "https://api.example.com", Model = "gpt-test", ApiKey = "secret-key" };
        var client = new OpenAiCompatibleClient(http, opts, NoDelay);

        string json = await client.CompleteJsonAsync("sys", "usr", """{"type":"object"}""");

        json.Should().Be("""{"cues":[]}""");
        capturedAuth.Should().Be("Bearer secret-key");
        capturedBody.Should().Contain("json_schema");
    }

    [Fact]
    public async Task AnthropicClient_SendsToolUseSchema_AndExtractsToolInputJson()
    {
        var handler = new FakeHttpHandler((_, _) =>
        {
            string reply = """{"content":[{"type":"tool_use","name":"emit_structured_response","input":{"cues":[]}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Provider = "anthropic", Endpoint = "https://api.anthropic.com", Model = "claude-test", ApiKey = "ant-key" };
        var client = new AnthropicClient(http, opts, NoDelay);

        string json = await client.CompleteJsonAsync("sys", "usr", """{"type":"object"}""");

        json.Should().Be("""{"cues":[]}""");
    }

    [Fact]
    public async Task LinguisticAnalyzer_RetriesOnceOnInvalidJson_ThenAcceptsValidReply()
    {
        int chatCalls = 0;
        var handler = new FakeHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
            {
                return JsonResponse("""{"models":[{"name":"qwen3.5:9b"}]}""");
            }

            chatCalls++;
            if (chatCalls == 1)
            {
                // Pass A attempt 1: invalid JSON
                return OllamaChatResponse("NOT VALID JSON AT ALL");
            }

            if (chatCalls == 2)
            {
                // Pass A retry: valid JSON
                return OllamaChatResponse("""
                    {
                      "cues": [
                        {
                          "category": "hedging",
                          "segmentIds": ["s0002"],
                          "quote": "може би, доколкото си спомням",
                          "explanation": "Multiple hedging qualifiers reduce commitment to the statement.",
                          "confidence": 0.78,
                          "severity": "low"
                        }
                      ]
                    }
                    """);
            }

            // Pass B: empty claims
            return OllamaChatResponse("""{"claims":[]}""");
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Model = "qwen3.5:9b" };
        var client = new OllamaClient(http, opts, NoDelay);
        var analyzer = new LinguisticAnalyzer(client, new PromptLibrary(), Options.Create(opts));

        Transcript trn = BuildSampleBgTranscript();
        AnalysisSettings settings = BuildSettings();

        LinguisticAnalysis result = await analyzer.AnalyzeAsync(trn, settings);

        chatCalls.Should().Be(3, "Pass A failed once, retried once, then Pass B ran");
        result.Completed.Should().BeTrue();
        result.Quality.Should().Equal(QualityFlag.Ok);
        result.Cues.Should().ContainSingle().Which.Category.Should().Be(CueCategory.Hedging);
    }

    [Fact]
    public void LlmResponseValidator_DropsHallucinatedQuote_BannedWord_UnknownSegmentId_AndLowConfidence()
    {
        Transcript trn = BuildSampleBgTranscript();
        var warnings = new List<string>();

        string rawJson = """
            {
              "cues": [
                {
                  "category": "hedging",
                  "segmentIds": ["s0002"],
                  "quote": "totally fabricated text not in transcript",
                  "explanation": "Hallucinated quote should be dropped.",
                  "confidence": 0.90,
                  "severity": "medium"
                },
                {
                  "category": "evasive",
                  "segmentIds": ["s0002"],
                  "quote": "може би, доколкото си спомням",
                  "explanation": "The speaker is clearly lying about Tuesday.",
                  "confidence": 0.90,
                  "severity": "high"
                },
                {
                  "category": "deflection",
                  "segmentIds": ["s9999"],
                  "quote": "може би, доколкото си спомням",
                  "explanation": "Unknown segment ID should be dropped.",
                  "confidence": 0.90,
                  "severity": "medium"
                },
                {
                  "category": "hedging",
                  "segmentIds": ["s0002"],
                  "quote": "може би, доколкото си спомням",
                  "explanation": "Below confidence floor should be dropped.",
                  "confidence": 0.45,
                  "severity": "low"
                },
                {
                  "category": "hedging",
                  "segmentIds": ["s0002"],
                  "quote": "може би, доколкото си спомням",
                  "explanation": "Stacked qualifiers reduce commitment to the timeline.",
                  "confidence": 0.80,
                  "severity": "low"
                }
              ]
            }
            """;

        ValidationOutcome<Cue> outcome = LlmResponseValidator.ValidatePassA(
            rawJson,
            trn.Segments,
            new Thresholds(),
            subjectSpeaker: "S2",
            warnLog: warnings.Add);

        outcome.IsValidJson.Should().BeTrue();
        outcome.DroppedCount.Should().Be(4);
        outcome.Items.Should().ContainSingle();
        outcome.Items[0].Category.Should().Be(CueCategory.Hedging);
        outcome.Items[0].StartSec.Should().BeApproximately(5.2, 0.01, "word-level narrowing should match the quote span");
        outcome.Items[0].EndSec.Should().BeApproximately(7.4, 0.01);
        warnings.Should().ContainSingle(w => w.Contains("banned word", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LinguisticAnalyzer_WhenOllamaUnreachable_ReturnsLlmUnavailable_AndLexiconFallbackCues()
    {
        var handler = new FakeHttpHandler((_, _) => throw new HttpRequestException("Connection refused"));

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Model = "qwen3.5:9b" };
        var client = new OllamaClient(http, opts, NoDelay);
        var analyzer = new LinguisticAnalyzer(client, new PromptLibrary(), Options.Create(opts));

        Transcript trn = BuildSampleBgTranscript();
        AnalysisSettings settings = BuildSettings();

        LinguisticAnalysis result = await analyzer.AnalyzeAsync(trn, settings);

        result.Completed.Should().BeFalse();
        result.Quality.Should().Equal(QualityFlag.LlmUnavailable);
        result.Cues.Should().ContainSingle()
            .Which.Should().Satisfy<Cue>(c =>
            {
                c.Source.Should().Be(CueSource.Lexicon);
                c.Category.Should().Be(CueCategory.Hedging);
                c.Confidence.Should().Be(0.5);
                c.Severity.Should().Be(Severity.Low);
            });
    }

    [Fact]
    public async Task LinguisticAnalyzer_PassBAndPassC_CreatesContradictionCueWithBothQuotes()
    {
        int chatCalls = 0;
        var handler = new FakeHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.Ordinal))
            {
                return JsonResponse("""{"models":[{"name":"qwen3.5:9b"}]}""");
            }

            chatCalls++;
            return chatCalls switch
            {
                1 => OllamaChatResponse("""{"cues":[]}"""), // Pass A
                2 => OllamaChatResponse("""
                    {
                      "claims": [
                        { "segmentId": "s0001", "text": "I arrived at 9 AM.", "subject": "arrival", "timeReference": "09:00", "place": null, "quantities": [] },
                        { "segmentId": "s0002", "text": "I was still at home until noon.", "subject": "location", "timeReference": "12:00", "place": "home", "quantities": [] }
                      ]
                    }
                    """), // Pass B
                _ => OllamaChatResponse("""
                    {
                      "contradictions": [
                        {
                          "claimIdA": "k0001",
                          "claimIdB": "k0002",
                          "explanation": "Speaker stated arriving at 9 AM, then stated remaining at home until noon.",
                          "confidence": 0.88,
                          "type": "temporal"
                        }
                      ]
                    }
                    """), // Pass C
            };
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions { Model = "qwen3.5:9b" };
        var client = new OllamaClient(http, opts, NoDelay);
        var analyzer = new LinguisticAnalyzer(client, new PromptLibrary(), Options.Create(opts));

        var trn = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            false,
            "test",
            [
                new TranscriptSegment("s0001", 1.0, 4.0, "I arrived at 9 AM.", LanguageCode.En, 0.95f, 0.01f, [], "S1"),
                new TranscriptSegment("s0002", 20.0, 24.0, "I was still at home until noon.", LanguageCode.En, 0.95f, 0.01f, [], "S1"),
            ]);

        LinguisticAnalysis result = await analyzer.AnalyzeAsync(trn, BuildSettings() with { SubjectSpeaker = "S1" });

        result.Claims.Should().HaveCount(2);
        result.Cues.Should().ContainSingle().Which.Should().Satisfy<Cue>(c =>
        {
            c.Category.Should().Be(CueCategory.Contradiction);
            c.StartSec.Should().Be(20.0, "contradiction cue is placed at claim B's time");
            c.Evidence.Should().HaveCount(2);
            c.Evidence[0].SegmentId.Should().Be("s0001");
            c.Evidence[1].SegmentId.Should().Be("s0002");
        });
    }

    [Fact]
    public void TranscriptWindowBuilder_SplitsAt60Sec_AndIncludesTwoContextSegments()
    {
        var segs = new List<TranscriptSegment>();
        for (int i = 0; i < 10; i++)
        {
            segs.Add(new TranscriptSegment($"s{i + 1:0000}", i * 15.0, (i + 1) * 15.0, $"Segment {i + 1} text.", LanguageCode.En, 0.95f, 0.01f, [], "S1"));
        }

        var trn = new Transcript(VeritasJson.SchemaVersion, LanguageCode.En, new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 }, false, "test", segs);
        IReadOnlyList<TranscriptWindow> windows = TranscriptWindowBuilder.BuildWindows(trn);

        windows.Should().HaveCountGreaterThanOrEqualTo(3);
        windows[0].ContextSegments.Should().BeEmpty();
        windows[1].ContextSegments.Should().HaveCount(2);
    }

    [Fact]
    public void TranscriptWindowBuilder_OverlapSegment_IncludesOverlapMarker()
    {
        var trn = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            false,
            "test",
            [
                new TranscriptSegment("s0001", 1.0, 3.0, "Clean line.", LanguageCode.En, 0.95f, 0.01f, [], "S1", Overlap: false),
                new TranscriptSegment("s0002", 3.0, 5.5, "Simultaneous speech.", LanguageCode.En, 0.92f, 0.01f, [], "S2", Overlap: true),
            ]);

        IReadOnlyList<TranscriptWindow> windows = TranscriptWindowBuilder.BuildWindows(trn);
        string msg = TranscriptWindowBuilder.FormatPassAUserMessage(windows[0], LanguageMode.En, LanguageCode.En, "S2", ["S1", "S2"]);

        msg.Should().Contain("[s0001] [1.0-3.0s] [S1] [en] Clean line.");
        msg.Should().Contain("[s0002] [3.0-5.5s] [S2] [en] [overlap] Simultaneous speech.");
    }

    [Fact]
    public void LlmResponseValidator_DropsEvasiveAndDeflectionOnOverlapSegments_KeepsHedgingAndNonOverlap()
    {
        var segments = new List<TranscriptSegment>
        {
            new("s0001", 0.0, 3.0, "Did you authorize the transfer?", LanguageCode.En, 0.95f, 0.01f, [], "S1", Overlap: false),
            new("s0002", 2.6, 7.0, "That is another topic, I guess sort of maybe, why are you asking me?", LanguageCode.En, 0.92f, 0.01f, [], "S2", Overlap: true),
            new("s0003", 7.2, 10.0, "Let us move on to another subject.", LanguageCode.En, 0.94f, 0.01f, [], "S2", Overlap: false),
        };

        string rawJson = """
            {
              "cues": [
                {
                  "category": "evasive",
                  "segmentIds": ["s0002"],
                  "quote": "That is another topic",
                  "explanation": "Avoids answering the direct question.",
                  "confidence": 0.85,
                  "severity": "medium"
                },
                {
                  "category": "deflection",
                  "segmentIds": ["s0002"],
                  "quote": "why are you asking me?",
                  "explanation": "Counters the question with a question.",
                  "confidence": 0.82,
                  "severity": "medium"
                },
                {
                  "category": "hedging",
                  "segmentIds": ["s0002"],
                  "quote": "I guess sort of maybe",
                  "explanation": "Stacked qualifiers reduce commitment.",
                  "confidence": 0.80,
                  "severity": "low"
                },
                {
                  "category": "evasive",
                  "segmentIds": ["s0002", "s0003"],
                  "quote": "Let us move on to another subject",
                  "explanation": "Non-answer continues into a clean segment.",
                  "confidence": 0.78,
                  "severity": "low"
                }
              ]
            }
            """;

        var warnings = new List<string>();
        ValidationOutcome<Cue> outcome = LlmResponseValidator.ValidatePassA(
            rawJson,
            segments,
            new Thresholds(),
            subjectSpeaker: "S2",
            warnLog: warnings.Add);

        outcome.IsValidJson.Should().BeTrue();
        outcome.DroppedCount.Should().Be(2);
        outcome.DropStats!.Overlap.Should().Be(2);
        warnings.Should().HaveCount(2);
        warnings.Should().OnlyContain(w => w.Contains("overlap", StringComparison.OrdinalIgnoreCase));
        outcome.Items.Select(c => c.Category).Should().Equal(CueCategory.Hedging, CueCategory.Evasive);
    }

    private static Transcript BuildSampleBgTranscript()
    {
        return new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "test",
            [
                new TranscriptSegment("s0001", 0.0, 4.0, "Кога подписахте документа?", LanguageCode.Bg, 0.95f, 0.01f, [], "S1"),
                new TranscriptSegment(
                    "s0002",
                    5.0,
                    9.0,
                    "Ами може би, доколкото си спомням, беше вторник.",
                    LanguageCode.Bg,
                    0.94f,
                    0.01f,
                    [
                        new TranscriptWord("s0002w001", "Ами", 5.0, 5.2, 0.95f),
                        new TranscriptWord("s0002w002", "може", 5.2, 5.6, 0.95f),
                        new TranscriptWord("s0002w003", "би,", 5.6, 5.9, 0.95f),
                        new TranscriptWord("s0002w004", "доколкото", 6.0, 6.6, 0.95f),
                        new TranscriptWord("s0002w005", "си", 6.6, 6.8, 0.95f),
                        new TranscriptWord("s0002w006", "спомням,", 6.8, 7.4, 0.95f),
                        new TranscriptWord("s0002w007", "беше", 7.5, 8.0, 0.95f),
                        new TranscriptWord("s0002w008", "вторник.", 8.0, 8.9, 0.95f),
                    ],
                    "S2"),
            ]);
    }

    private static AnalysisSettings BuildSettings() => new(
        LanguageMode.AutoCodeSwitch,
        "test",
        Denoise: false,
        EnableVision: false,
        EnableLlm: true,
        BaselineSec: 30.0,
        SubjectRanges: null,
        Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "qwen3.5:9b", 0.0, 8192),
        Thresholds: new Thresholds(),
        SubjectSpeaker: "S2");

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage OllamaChatResponse(string assistantContent)
    {
        string envelope = JsonSerializer.Serialize(new
        {
            message = new { role = "assistant", content = assistantContent },
        });
        return JsonResponse(envelope);
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public FakeHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;
            return _responder(request, body);
        }
    }
}
