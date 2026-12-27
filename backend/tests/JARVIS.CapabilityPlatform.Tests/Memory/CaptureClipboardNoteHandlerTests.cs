using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class CaptureClipboardNoteHandlerTests
{
    [Theory]
    [InlineData("Clipboard fixture")]
    [InlineData("")]
    public async Task ReadsClipboardWhenNoTextIsSupplied(string clipboardText)
    {
        var writer = new RecordingWriter();
        var handler = new CaptureClipboardNoteHandler(writer, NullLogger<CaptureClipboardNoteHandler>.Instance,
            _ => Task.FromResult<string?>(clipboardText));

        var result = await handler.ExecuteAsync(new Dictionary<string, object>(), CancellationToken.None);

        if (clipboardText.Length == 0)
        {
            Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
            Assert.Null(writer.Request);
        }
        else
        {
            Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
            Assert.Equal(clipboardText, writer.Request?.Content);
            Assert.Equal(PrivacyTier.Sensitive, writer.Request?.SensitivityClassification);
        }
    }

    [Fact]
    public async Task SuppliedTextDoesNotReadClipboard()
    {
        var writer = new RecordingWriter();
        var handler = new CaptureClipboardNoteHandler(writer, NullLogger<CaptureClipboardNoteHandler>.Instance,
            _ => throw new InvalidOperationException("Unexpected clipboard read"));

        var result = await handler.ExecuteAsync(new CaptureClipboardNoteArgs { Text = "Explicit fixture" }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal("Explicit fixture", writer.Request?.Content);
    }

    private sealed class RecordingWriter : IMemoryWrite
    {
        public MemoryWriteRequest? Request { get; private set; }

        public Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default)
        {
            Request = request;
            return Task.FromResult(new MemoryWriteResult(true));
        }
    }
}
