using FluentAssertions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;
using VeritasCue.Transcription;
using Whisper.net.LibraryLoader;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class WhisperDeviceTests
{
    [Fact]
    public void BuildRuntimeOrder_AutoTriesCuda12ThenCudaThenVulkanThenCpu()
    {
        List<RuntimeLibrary> order = WhisperFactoryProvider.BuildRuntimeOrder(WhisperDevice.Auto);

        order.Should().ContainInOrder(
            RuntimeLibrary.Cuda12,
            RuntimeLibrary.Cuda,
            RuntimeLibrary.Vulkan,
            RuntimeLibrary.Cpu);
    }

    [Fact]
    public void BuildRuntimeOrder_VulkanExcludesCudaAndFallsBackToCpu()
    {
        List<RuntimeLibrary> order = WhisperFactoryProvider.BuildRuntimeOrder(WhisperDevice.Vulkan);

        order.Should().Equal(RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu);
        order.Should().NotContain(RuntimeLibrary.Cuda);
        order.Should().NotContain(RuntimeLibrary.Cuda12);
    }

    [Fact]
    public void BuildRuntimeOrder_CpuSelectsCpuOnly()
    {
        List<RuntimeLibrary> order = WhisperFactoryProvider.BuildRuntimeOrder(WhisperDevice.Cpu);

        order.Should().Equal(RuntimeLibrary.Cpu);
    }

    [Fact]
    public void BuildRuntimeOrder_CudaPrefersCuda12ForPascalCompatibility()
    {
        List<RuntimeLibrary> order = WhisperFactoryProvider.BuildRuntimeOrder(WhisperDevice.Cuda);

        order.Should().Equal(RuntimeLibrary.Cuda12, RuntimeLibrary.Cuda, RuntimeLibrary.Cpu);
    }

    [Fact]
    public void EvaluateRuntimeOutcome_RequestedGpuUnavailable_ProducesFallbackQualityNote()
    {
        (string cudaLabel, string? cudaNote) = WhisperFactoryProvider.EvaluateRuntimeOutcome(
            WhisperDevice.Cuda,
            RuntimeLibrary.Cpu,
            effectiveGpu: false,
            initError: null);

        cudaLabel.Should().Be("CPU (fallback)");
        cudaNote.Should().Contain("CUDA").And.Contain("CPU");

        (string vulkanLabel, string? vulkanNote) = WhisperFactoryProvider.EvaluateRuntimeOutcome(
            WhisperDevice.Vulkan,
            RuntimeLibrary.Cpu,
            effectiveGpu: false,
            initError: null);

        vulkanLabel.Should().Be("CPU (fallback)");
        vulkanNote.Should().Contain("Vulkan").And.Contain("CPU");
    }

    [Fact]
    public void EvaluateRuntimeOutcome_GpuInitError_ProducesFallbackNote()
    {
        (string label, string? note) = WhisperFactoryProvider.EvaluateRuntimeOutcome(
            WhisperDevice.Auto,
            RuntimeLibrary.Vulkan,
            effectiveGpu: false,
            initError: "device lost");

        label.Should().Be("CPU (fallback)");
        note.Should().Contain("device lost").And.Contain("CPU");
    }

    [Fact]
    public void EvaluateRuntimeOutcome_LoadedGpu_SucceedsWithoutFallbackNote()
    {
        (string cudaLabel, string? cudaNote) = WhisperFactoryProvider.EvaluateRuntimeOutcome(
            WhisperDevice.Auto,
            RuntimeLibrary.Cuda12,
            effectiveGpu: true,
            initError: null);

        cudaLabel.Should().Be("CUDA (Cuda12)");
        cudaNote.Should().BeNull();

        (string vulkanLabel, string? vulkanNote) = WhisperFactoryProvider.EvaluateRuntimeOutcome(
            WhisperDevice.Vulkan,
            RuntimeLibrary.Vulkan,
            effectiveGpu: true,
            initError: null);

        vulkanLabel.Should().Be("Vulkan");
        vulkanNote.Should().BeNull();
    }

    [Fact]
    public void CueFusionService_PropagatesTranscriptFallbackQualityNoteToLimitations()
    {
        var source = new MediaSource(SourceKind.LocalFile, "test.mp4", "test.mp4", "test", null, null, DateTimeOffset.UtcNow);
        var probe = new MediaProbe(10.0, true, true, "h264", 1280, 720, 30.0, "aac", 16000, 1);
        var settings = new AnalysisSettings(
            LanguageMode.Bg,
            "ggml-large-v3-turbo-q5_0.bin",
            false,
            false,
            false,
            30.0,
            null,
            null,
            new Thresholds());
        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "ggml-large-v3-turbo-q5_0.bin",
            [],
            QualityNotes: ["Whisper CUDA runtime unavailable; fell back to CPU."]);
        var acoustics = new AcousticAnalysis(
            VeritasJson.SchemaVersion,
            20.0,
            [],
            new BaselineStats(0, 10, 8, false, 150, 10, -20, 2, 4.0, 0.5, 0.6, null, null),
            [],
            []);

        AnalysisReport report = new CueFusionService().Fuse(
            source,
            probe,
            settings,
            transcript,
            diarization: null,
            acoustics);

        report.Limitations.Should().NotBeNull();
        report.Limitations.Should().Contain("Whisper CUDA runtime unavailable; fell back to CPU.");
    }
}
