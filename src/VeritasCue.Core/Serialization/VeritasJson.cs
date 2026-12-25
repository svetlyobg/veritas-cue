using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using VeritasCue.Core.Models;

namespace VeritasCue.Core.Serialization;

[JsonSerializable(typeof(AnalysisReport))]
[JsonSerializable(typeof(MediaSource))]
[JsonSerializable(typeof(MediaProbe))]
[JsonSerializable(typeof(Transcript))]
[JsonSerializable(typeof(DiarizationResult))]
[JsonSerializable(typeof(AcousticAnalysis))]
[JsonSerializable(typeof(VisionAnalysis))]
[JsonSerializable(typeof(LinguisticAnalysis))]
[JsonSerializable(typeof(JobManifest))]
[JsonSerializable(typeof(AnalysisSettings))]
[JsonSerializable(typeof(PipelineProgress))]
[JsonSerializable(typeof(SpeakerEditLog))]
[JsonSerializable(typeof(SubjectRangeEditLog))]
public sealed partial class VeritasJsonContext : JsonSerializerContext
{
}

public static class VeritasJson
{
    public const string SchemaVersion = "1.0";

    public const string DefaultDisclaimer =
        "These indicators reflect stress, hesitation, cognitive load or inconsistency. They are not proof of deception.";

    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static VeritasJsonContext Context { get; } = new(Options);

    public static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
