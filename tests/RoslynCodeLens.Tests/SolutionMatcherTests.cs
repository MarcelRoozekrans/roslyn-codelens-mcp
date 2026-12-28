using RoslynCodeLens;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tests;

public class SolutionMatcherTests
{
    private static readonly string A = Path.GetFullPath("/tmp/x/A.sln");
    private static readonly string Data = Path.GetFullPath("/tmp/y/DATA.sln");
    private static readonly string Web = Path.GetFullPath("/tmp/z/Web.slnx");
    private static readonly string[] Keys = [A, Data, Web];

    [Fact]
    public void Match_FullPath_WinsWhereSubstringIsAmbiguous()
    {
        // The first key's path is a substring of the second, so substring matching alone is ambiguous.
        var nested = Path.GetFullPath("/tmp/b/tmp/x/A.sln");
        Assert.Equal(A, SolutionMatcher.Match([A, nested], A));
    }

    [Fact]
    public void Match_FullPathWithDotSegment_Matches() =>
        // Built from the key so the name is fully qualified on every platform, a drive included on Windows.
        Assert.Equal(A, SolutionMatcher.Match(Keys, Path.Combine(Path.GetDirectoryName(A)!, ".", "A.sln")));

    [Fact]
    public void Match_RelativeFileName_SharedByTwoSolutions_IsAmbiguous()
    {
        // A bare file name must not be read as a path under the server's working directory: with
        // one worktree per agent, that would silently pick the checkout the server started in.
        var underCwd = Path.GetFullPath("App.sln");
        var worktree = Path.GetFullPath("/tmp/wt-2/App.sln");

        var ex = Assert.Throws<McpToolException>(() => SolutionMatcher.Match([underCwd, worktree], "App.sln"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
    }

    [CaseInsensitivePathsFact]
    public void Match_FullPathDifferentCase_Matches() =>
        Assert.Equal(A, SolutionMatcher.Match(Keys, A.ToUpperInvariant()));

    [CaseSensitivePathsFact]
    public void Match_FullPath_NeverMatchesOneThatDiffersOnlyInCase()
    {
        var other = Path.Combine(Path.GetDirectoryName(A)!, "a.sln");

        Assert.Equal(A, SolutionMatcher.Match([other, A], A));
        Assert.Equal(other, SolutionMatcher.Match([other, A], other));
        Assert.Throws<McpToolException>(() => SolutionMatcher.Match([other], A));
    }

    [Fact]
    public void Match_FullPathOfASolutionThatIsNotLoaded_IsNotFound()
    {
        // The path is part of the loaded one, which is another file.
        var ex = Assert.Throws<McpToolException>(() => SolutionMatcher.Match([A + "x"], A));

        Assert.Equal(ToolErrorCode.ProjectNotFound, ex.Code);

        // An error names the other solutions by file name only. Their paths are for list_solutions.
        Assert.Contains("Available: A.slnx", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(A + "x", ex.Message, StringComparison.Ordinal);
        Assert.Contains("list_solutions shows the full paths", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Match_FullPathOfAFolder_MatchesTheSolutionInIt() =>
        Assert.Equal(Web, SolutionMatcher.Match(Keys, Path.GetDirectoryName(Web)!));

    [Theory]
    [InlineData("Foo.sln")]
    [InlineData("Foo.slnx")]
    public void Match_FullPathOfAFolderNamedLikeASolution_MatchesTheSolutionInIt(string folderName)
    {
        var folder = Path.Combine(Path.GetDirectoryName(Web)!, folderName);
        var inFolder = Path.Combine(folder, "App.slnx");
        var besideIt = folder + ".old.slnx";

        Assert.Equal(inFolder, SolutionMatcher.Match([besideIt, inFolder], folder));
        Assert.Equal(folder, SolutionMatcher.Match([inFolder, folder], folder));
        Assert.Throws<McpToolException>(() => SolutionMatcher.Match([besideIt], folder));
    }

    [Fact]
    public void Match_FullPathOfAFolderWithDotSegment_MatchesTheSolutionInIt() =>
        Assert.Equal(Web, SolutionMatcher.Match(Keys, Path.Combine(Path.GetDirectoryName(Web)!, "..", "z")));

    [Fact]
    public void Match_FileName_WinsOverSubstring() =>
        Assert.Equal(A, SolutionMatcher.Match(Keys, "a.sln"));

    [Fact]
    public void Match_Substring_UniqueMatch() =>
        Assert.Equal(Web, SolutionMatcher.Match(Keys, "Web"));

    [Fact]
    public void Match_Substring_Ambiguous_Throws()
    {
        var ex = Assert.Throws<McpToolException>(() => SolutionMatcher.Match(Keys, ".sln"));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
    }

    [Fact]
    public void Match_NoMatch_Throws()
    {
        var ex = Assert.Throws<McpToolException>(() => SolutionMatcher.Match(Keys, "Nope"));
        Assert.Equal(ToolErrorCode.ProjectNotFound, ex.Code);
    }

    [Fact]
    public void Match_DriveRelativePath_SharedFileName_IsAmbiguousOnWindows()
    {
        // `\repo\App.sln` is rooted but not fully qualified on Windows: it depends on the current drive,
        // so it must not pick C:\repo\App.sln over D:\repo\App.sln. Off Windows there are no drives and
        // the case does not exist. The Windows CI job runs this class.
        if (!OperatingSystem.IsWindows())
            return;

        var ex = Assert.Throws<McpToolException>(() =>
            SolutionMatcher.Match([@"C:\repo\App.sln", @"D:\repo\App.sln"], @"\repo\App.sln"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
    }

    [Fact]
    public void Match_PathWithInvalidCharacter_IsNotFound()
    {
        // GetFullPath rejects the NUL character; the name then simply matches no tier.
        var ex = Assert.Throws<McpToolException>(() =>
            SolutionMatcher.Match(Keys, Path.Combine(Path.GetDirectoryName(A)!, "A\0.sln")));
        Assert.Equal(ToolErrorCode.ProjectNotFound, ex.Code);
    }
}
