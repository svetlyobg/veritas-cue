using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class SrtReaderTests
{
    [Fact]
    public void Parse_ValidBgAndEnSrt_ProducesProportionalWordsAndModelName()
    {
        string srt = """
            1
            00:00:01,000 --> 00:00:04,000
            <i>Добър ден</i>, благодаря за поканата.

            2
            00:00:05,500 --> 00:00:08,500
            Thank you for having me here.
            """;

        Transcript tr = SrtReader.Parse(srt, LanguageMode.AutoCodeSwitch);

        tr.ModelName.Should().Be(SrtReader.ImportedModelName);
        tr.Segments.Should().HaveCount(2);
        tr.Segments[0].Text.Should().Be("Добър ден, благодаря за поканата.");
        tr.Segments[0].Language.Should().Be(LanguageCode.Bg);
        tr.Segments[0].Words.Should().HaveCount(5);
        tr.Segments[0].Words[0].StartSec.Should().Be(1.0);
        tr.Segments[0].Words[^1].EndSec.Should().Be(4.0);

        tr.Segments[1].Language.Should().Be(LanguageCode.En);
        tr.CodeSwitchingDetected.Should().BeTrue();
        SrtReader.HasNoPunctuation(tr).Should().BeFalse();
    }

    [Fact]
    public void HasNoPunctuation_FlagsUnpunctuatedImportedTranscript()
    {
        string srt = """
            1
            00:00:00,000 --> 00:00:05,000
            this is a test transcript with more than ten words and zero punctuation at all
            """;

        Transcript tr = SrtReader.Parse(srt, LanguageMode.En);
        SrtReader.HasNoPunctuation(tr).Should().BeTrue();
    }
}
