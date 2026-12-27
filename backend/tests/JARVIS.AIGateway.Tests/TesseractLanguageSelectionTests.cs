using JARVIS.AIGateway.Vision;

namespace JARVIS.AIGateway.Tests;

/// <summary>F25: OCR must start when only some requested language files are installed.</summary>
public sealed class TesseractLanguageSelectionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tessdata").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void OnlyEnglishInstalled_UsesEnglish()
    {
        File.WriteAllText(Path.Combine(_dir, "eng.traineddata"), "");

        Assert.Equal("eng", TesseractOCRService.InstalledLanguages("eng+hin", _dir, out var missing));
        Assert.Equal(["hin"], missing);
    }

    [Fact]
    public void BothInstalled_UsesBoth()
    {
        File.WriteAllText(Path.Combine(_dir, "eng.traineddata"), "");
        File.WriteAllText(Path.Combine(_dir, "hin.traineddata"), "");

        Assert.Equal("eng+hin", TesseractOCRService.InstalledLanguages("eng+hin", _dir, out var missing));
        Assert.Empty(missing);
    }

    [Fact]
    public void NoneInstalled_KeepsRequestSoTheEngineReportsIt()
    {
        Assert.Equal("eng+hin", TesseractOCRService.InstalledLanguages("eng+hin", _dir, out _));
    }
}
