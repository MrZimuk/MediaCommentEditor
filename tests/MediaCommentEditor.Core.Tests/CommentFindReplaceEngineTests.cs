using System.Text.RegularExpressions;
using MediaCommentEditor.Core.IO;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class CommentFindReplaceEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly MediaCommentService _service = new();

    public CommentFindReplaceEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mce_fr_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void Evaluate_RespectsMatchCaseOption()
    {
        var insensitive = new FindReplaceOptions("Trip", "Journey", MatchCase: false);
        Assert.True(CommentFindReplaceEngine.TryCompile(insensitive, out Regex? reInsensitive, out _));
        FindReplaceMatchResult? r1 = CommentFindReplaceEngine.Evaluate("trip notes\nTRIP 2026", reInsensitive!, insensitive);
        Assert.NotNull(r1);
        Assert.Equal(2, r1.MatchCount);
        Assert.Equal("Journey notes\nJourney 2026", r1.ReplacedComment);

        var sensitive = new FindReplaceOptions("Trip", "Journey", MatchCase: true);
        Assert.True(CommentFindReplaceEngine.TryCompile(sensitive, out Regex? reSensitive, out _));
        Assert.Null(CommentFindReplaceEngine.Evaluate("trip notes\nTRIP 2026", reSensitive!, sensitive));
        FindReplaceMatchResult? r2 = CommentFindReplaceEngine.Evaluate("Trip notes\ntrip", reSensitive!, sensitive);
        Assert.NotNull(r2);
        Assert.Equal(1, r2.MatchCount);
        Assert.Equal("Journey notes\ntrip", r2.ReplacedComment);
    }

    [Fact]
    public void Evaluate_RespectsWholeWordForAsciiAndCyrillic()
    {
        var opts = new FindReplaceOptions("cat", "dog", MatchCase: false, WholeWord: true);
        Assert.True(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out _));

        Assert.Null(CommentFindReplaceEngine.Evaluate("catalog scatter", regex!, opts));
        FindReplaceMatchResult? matched = CommentFindReplaceEngine.Evaluate("My cat and catalog", regex!, opts);
        Assert.NotNull(matched);
        Assert.Equal(1, matched.MatchCount);
        Assert.Equal("My dog and catalog", matched.ReplacedComment);

        var cyrOpts = new FindReplaceOptions("лес", "бор", MatchCase: false, WholeWord: true);
        Assert.True(CommentFindReplaceEngine.TryCompile(cyrOpts, out Regex? cyrRegex, out _));
        Assert.Null(CommentFindReplaceEngine.Evaluate("лесной перелесок", cyrRegex!, cyrOpts));
        FindReplaceMatchResult? cyrMatch = CommentFindReplaceEngine.Evaluate("Тёмный лес, лесной край", cyrRegex!, cyrOpts);
        Assert.NotNull(cyrMatch);
        Assert.Equal(1, cyrMatch.MatchCount);
        Assert.Equal("Тёмный бор, лесной край", cyrMatch.ReplacedComment);
    }

    [Fact]
    public void Evaluate_LiteralModeDoesNotExpandDollarTokens()
    {
        var opts = new FindReplaceOptions("PRICE", "$100 $$", UseRegex: false);
        Assert.True(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out _));

        FindReplaceMatchResult? res = CommentFindReplaceEngine.Evaluate("Tag: PRICE", regex!, opts);
        Assert.NotNull(res);
        Assert.Equal("Tag: $100 $$", res.ReplacedComment);
    }

    [Fact]
    public void Evaluate_HandlesMultilineFindAndReplace()
    {
        var opts = new FindReplaceOptions("a\r\n\r\nb", "a\r\nb");
        Assert.True(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out _));

        FindReplaceMatchResult? res = CommentFindReplaceEngine.Evaluate("a\n\nb\nc", regex!, opts);
        Assert.NotNull(res);
        Assert.Equal(1, res.MatchCount);
        Assert.Equal("a\nb\nc", res.ReplacedComment);
        Assert.Contains("↵", res.BeforeSnippet);
    }

    [Fact]
    public void Evaluate_RegexModeSupportsCaptureGroupsAndNewlineEscapes()
    {
        var opts = new FindReplaceOptions(@"(\d{4})-(\d{2})", @"$2/$1\nDone", UseRegex: true);
        Assert.True(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out _));

        FindReplaceMatchResult? res = CommentFindReplaceEngine.Evaluate("Date: 2026-12", regex!, opts);
        Assert.NotNull(res);
        Assert.Equal("Date: 12/2026\nDone", res.ReplacedComment);
    }

    [Fact]
    public void TryCompile_InvalidRegexReturnsErrorMessage()
    {
        var opts = new FindReplaceOptions("[unclosed", "x", UseRegex: true);
        Assert.False(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out string? error));
        Assert.Null(regex);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void FindAndReplaceAcrossFiles_UpdatesCommentsAndPreservesTimestamps()
    {
        string jpgPath = Path.Combine(_tempDir, "sample.jpg");
        File.WriteAllBytes(jpgPath, [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00, 0x11, 0xFF, 0xD9]);
        _service.WriteComment(jpgPath, "OldTag\nSecond line");

        FileTimestamps expectedTs = new(
            new DateTime(2020, 03, 14, 10, 20, 30, 400, DateTimeKind.Utc).ToFileTimeUtc(),
            new DateTime(2020, 03, 14, 10, 20, 30, 400, DateTimeKind.Utc).ToFileTimeUtc(),
            new DateTime(2021, 07, 08, 15, 16, 17, 250, DateTimeKind.Utc).ToFileTimeUtc());
        FileTimestampPreserver.ApplyToPath(jpgPath, expectedTs);

        var opts = new FindReplaceOptions("OldTag", "NewTag");
        Assert.True(CommentFindReplaceEngine.TryCompile(opts, out Regex? regex, out _));
        string? existing = _service.ReadComment(jpgPath);
        FindReplaceMatchResult? match = CommentFindReplaceEngine.Evaluate(existing, regex!, opts);
        Assert.NotNull(match);

        MediaWriteResult writeRes = _service.WriteComment(jpgPath, match.ReplacedComment);
        Assert.True(writeRes.Success, writeRes.ErrorMessage);
        FileTimestamps actualTs = FileTimestampPreserver.Capture(jpgPath);
        Assert.Equal(expectedTs.CreationFileTime, actualTs.CreationFileTime);
        Assert.Equal(expectedTs.LastWriteFileTime, actualTs.LastWriteFileTime);
        Assert.Equal("NewTag\nSecond line", _service.ReadComment(jpgPath));
    }
}
