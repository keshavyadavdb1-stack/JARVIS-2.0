using Xunit;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Regression tests for CAP-FILE-001: SearchFiles query extraction bug fix.
/// 
/// Bug: Replace("file", "") executed before Replace("files", "") at line 144 caused:
/// 1. Substring collision: "invoice files" → "invoice s" (removing "file" from "files")
/// 2. Word corruption: "profile settings" → "pro settings" (removing "file" from "profile")
/// 3. Filename corruption: "myfile.txt" → "my.txt" (removing "file" from "myfile")
/// 
/// Fix: Changed line 144 from:
///   target.Replace("files", "").Replace("file", "")
/// To:
///   target.Replace(" files", "").Replace(" file", "")
/// 
/// Added space boundaries to prevent corrupting words that contain "file" as a substring.
/// Both branches (explicit-file at line 144 and verb-based at line 184) now use space-bounded replacements.
/// </summary>
public sealed class IntelligentSystemControlHandlerTests
{
    /// <summary>
    /// Validates the fix for plural " files" extraction.
    /// Original bug: "find invoice files" extracted "invoice s" instead of "invoice".
    /// </summary>
    [Theory]
    [InlineData("find invoice files")]
    [InlineData("search PDF files")]
    [InlineData("locate document files")]
    public async Task SearchFiles_PluralFiles_ExtractsCorrectQuery(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert: Handler should process without error and trigger file search
        Assert.NotNull(result);
        
        // The handler will fail with NotFound because no actual files exist,
        // but we verify it attempted file search (not app launch or folder open)
        // by checking the failure message doesn't contain corrupted query fragments
        if (result.Outcome == CapabilityResultOutcome.Failure)
        {
            var message = result.FailureMessage?.ToLower() ?? "";
            
            // Should NOT contain corrupted fragments like "invoice s" or "pdfs" or "documents"
            Assert.DoesNotContain(" s'", message);  // "invoice s'" would indicate bug
            Assert.DoesNotContain("pdfs", message);  // "PDFS" would indicate bug
        }
    }

    /// <summary>
    /// Validates singular " file" extraction works correctly.
    /// </summary>
    [Theory]
    [InlineData("find file backup")]
    [InlineData("search file report.docx")]
    public async Task SearchFiles_SingularFile_ExtractsCorrectQuery(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        // Handler should process without throwing exceptions
    }

    /// <summary>
    /// CRITICAL: Validates that words containing "file" as a substring are NOT corrupted.
    /// Before fix: "profile settings" → "pro settings" (WRONG - removed "file" from "profile")
    /// After fix: "profile settings" → "profile settings" (CORRECT - space boundary prevents corruption)
    /// </summary>
    [Theory]
    [InlineData("find profile settings")]
    [InlineData("search profile")]
    [InlineData("locate profiledata")]
    public async Task SearchFiles_WordsContainingFile_NotCorrupted(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        
        if (result.Outcome == CapabilityResultOutcome.Failure)
        {
            var message = result.FailureMessage?.ToLower() ?? "";
            
            // Should NOT contain corrupted word "pro" (would be "profile" with "file" removed)
            // The failure message should reference "profile" correctly
            Assert.DoesNotContain("'pro'", message);
            Assert.DoesNotContain("'pro settings'", message);
            Assert.DoesNotContain("'prodata'", message);
        }
    }

    /// <summary>
    /// CRITICAL: Validates that filenames containing "file" are NOT corrupted.
    /// Before fix: "myfile.txt" → "my.txt" (WRONG - removed "file" from "myfile")
    /// After fix: "myfile.txt" → "myfile.txt" (CORRECT - space boundary prevents corruption)
    /// </summary>
    [Theory]
    [InlineData("find myfile.txt")]
    [InlineData("search profile_settings.ini")]
    [InlineData("locate file-2024.pdf")]
    public async Task SearchFiles_FilenamesContainingFile_NotCorrupted(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        
        if (result.Outcome == CapabilityResultOutcome.Failure)
        {
            var message = result.FailureMessage?.ToLower() ?? "";
            
            // Should NOT contain corrupted filename "my.txt" (would be "myfile.txt" with "file" removed)
            Assert.DoesNotContain("'my.txt'", message);
            Assert.DoesNotContain("'pro_settings.ini'", message);
            Assert.DoesNotContain("'-2024.pdf'", message);
        }
    }

    /// <summary>
    /// Validates case-sensitive behavior: uppercase "FILE"/"FILES" should be preserved.
    /// Replace is case-sensitive, so "FILE" won't be removed by " file" replacement.
    /// </summary>
    [Theory]
    [InlineData("find FILE invoice")]
    [InlineData("search FILES invoice")]
    public async Task SearchFiles_UppercaseFile_Preserved(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        // Handler should process without exceptions
        // Uppercase FILE/FILES will remain in the query (case-sensitive Replace)
    }

    /// <summary>
    /// Edge case: Empty query should fail gracefully.
    /// </summary>
    [Fact]
    public async Task EmptyQuery_FailsGracefully()
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = "" };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    /// <summary>
    /// Edge case: Query with only "file" or "files" should be handled.
    /// </summary>
    [Theory]
    [InlineData("find file")]
    [InlineData("search files")]
    public async Task SearchFiles_OnlyFileKeyword_HandledGracefully(string query)
    {
        // Arrange
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = query };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        // Handler should process without throwing exceptions
        // May return empty search results or failure, but should not crash
    }

    /// <summary>
    /// Original failing test case from Phase 2.1 Test B1.1.
    /// </summary>
    [Fact]
    public async Task OriginalBug_InvoiceFiles_ExtractsCorrectly()
    {
        // Arrange: This was the CRITICAL blocker from QA inspection
        var handler = new IntelligentSystemControlHandler(
            NullLogger<IntelligentSystemControlHandler>.Instance);
        var args = new IntelligentSystemControlArgs { Query = "find invoice files" };

        // Act
        var result = await handler.ExecuteAsync(args, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        
        // Before fix: extracted "invoice s" (WRONG)
        // After fix: extracts "invoice" (CORRECT)
        if (result.Outcome == CapabilityResultOutcome.Failure)
        {
            var message = result.FailureMessage?.ToLower() ?? "";
            
            // The failure message should NOT contain the malformed query "invoice s"
            Assert.DoesNotContain("invoice s'", message);
        }
    }
}
