using AITaskAgent.FileTools.Tools;

namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// ApplyChunk is the actual matching engine behind replace_file_content and
/// multi_replace_file_content: an LLM-supplied line range plus an exact-substring match, not a
/// regex. Its edge cases (range clamping, ambiguous matches, line-ending normalisation) are the
/// ones that silently corrupt a file if wrong, so they are worth pinning down directly rather
/// than only through the tools that call it.
/// </summary>
public class FileToolsHelperTests
{
    [Fact]
    public void Replaces_the_single_match_within_the_line_range()
    {
        var content = "line1\nline2\nold text\nline4";

        var result = FileToolsHelper.ApplyChunk(content, "old text", "new text", 3, 3, allowMultiple: false);

        Assert.Equal("line1\nline2\nnew text\nline4", result);
    }

    [Fact]
    public void Returns_null_when_the_target_is_not_found_in_range()
    {
        var content = "line1\nold text\nline3";

        // "old text" exists, but outside the searched window [2, 2] which only covers "old text"
        // itself moved out of range by pointing at line 3 instead.
        var result = FileToolsHelper.ApplyChunk(content, "old text", "new text", 3, 3, allowMultiple: false);

        Assert.Null(result);
    }

    [Fact]
    public void Throws_when_target_is_ambiguous_and_AllowMultiple_is_false()
    {
        var content = "dup\ndup\ndup";

        var ex = Assert.Throws<InvalidOperationException>(
            () => FileToolsHelper.ApplyChunk(content, "dup", "x", 1, 3, allowMultiple: false));

        Assert.Contains("more than once", ex.Message);
    }

    [Fact]
    public void Replaces_every_occurrence_in_range_when_AllowMultiple_is_true()
    {
        var content = "dup\ndup\ndup";

        var result = FileToolsHelper.ApplyChunk(content, "dup", "x", 1, 3, allowMultiple: true);

        Assert.Equal("x\nx\nx", result);
    }

    [Fact]
    public void Leaves_content_outside_the_window_untouched()
    {
        var content = "keep1\ntarget\nkeep2\ntarget\nkeep3";

        // Window [2,2] only covers the first "target"; the second, outside the window, is not a
        // candidate even though it is an exact duplicate of the string being searched for.
        var result = FileToolsHelper.ApplyChunk(content, "target", "hit", 2, 2, allowMultiple: false);

        Assert.Equal("keep1\nhit\nkeep2\ntarget\nkeep3", result);
    }

    [Fact]
    public void Keeps_CRLF_line_endings_of_the_file()
    {
        var content = "line1\r\nold\r\nline3";

        var result = FileToolsHelper.ApplyChunk(content, "old", "new", 2, 2, allowMultiple: false);

        Assert.Equal("line1\r\nnew\r\nline3", result);
    }

    [Fact]
    public void A_multiline_target_given_with_LF_matches_CRLF_text_and_the_replacement_takes_CRLF()
    {
        var content = "a\r\nold1\r\nold2\r\nz";

        var result = FileToolsHelper.ApplyChunk(content, "old1\nold2", "new1\nnew2\nnew3", 2, 3, allowMultiple: false);

        Assert.Equal("a\r\nnew1\r\nnew2\r\nnew3\r\nz", result);
    }

    [Fact]
    public void A_file_with_mixed_line_endings_only_changes_the_matched_text()
    {
        // Before, the whole file went to "\n" and back to the first break found ("\r\n"): every LF line became CRLF.
        var content = "crlf\r\nlf1\nold\nlf2\ncrlf\r\nend";

        var result = FileToolsHelper.ApplyChunk(content, "old", "new\nnext", 3, 3, allowMultiple: false);

        Assert.Equal("crlf\r\nlf1\nnew\nnext\nlf2\ncrlf\r\nend", result);
    }

    [Fact]
    public void An_empty_target_is_an_error_not_a_crash()
    {
        // With AllowMultiple, string.Replace threw ArgumentException, which escaped the tools.
        var ex = Assert.Throws<InvalidOperationException>(
            () => FileToolsHelper.ApplyChunk("line1\nline2", "", "x", 1, 2, allowMultiple: true));

        Assert.Contains("TargetContent is empty", ex.Message);
    }

    [Fact]
    public void A_start_line_past_the_end_of_the_file_says_so()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => FileToolsHelper.ApplyChunk("line1\nline2", "line2", "x", 5, 6, allowMultiple: false));

        Assert.Contains("past the end of the file, which has 2 lines", ex.Message);
    }

    [Fact]
    public void Clamps_a_range_past_end_of_file_instead_of_throwing()
    {
        var content = "line1\nline2";

        var result = FileToolsHelper.ApplyChunk(content, "line2", "replaced", 2, 999, allowMultiple: false);

        Assert.Equal("line1\nreplaced", result);
    }

    [Fact]
    public void A_range_with_start_after_end_says_so_instead_of_not_found()
    {
        var content = "line1\nline2\nline3";

        // Before it returned null, which the tools reported as "TargetContent was not found".
        var ex = Assert.Throws<InvalidOperationException>(
            () => FileToolsHelper.ApplyChunk(content, "line2", "x", 3, 1, allowMultiple: false));

        Assert.Contains("StartLine (3) is after EndLine (1)", ex.Message);
    }

    [Fact]
    public void Matching_is_literal_not_regex()
    {
        var content = "price: $5.00 (was $5x00)";

        // "$5.00" as a regex would also match "$5x00" via the unescaped '.'. ApplyChunk must not.
        var result = FileToolsHelper.ApplyChunk(content, "$5.00", "$3.00", 1, 1, allowMultiple: false);

        Assert.Equal("price: $3.00 (was $5x00)", result);
    }
}
