namespace RoslynCodeLens.Tests;

/// <summary>A stalled MSBuild evaluation must not hold up a solution load (#774).</summary>
public sealed class RestoreOutputLocatorTests
{
    [Fact]
    public void LacksAssetsFile_StalledEvaluation_AnswersTrueAndSkipsTheRemainingProjects()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var evaluated = 0;
        var locator = new RestoreOutputLocator(solutionPath: null, _ =>
        {
            Interlocked.Increment(ref evaluated);
            started.Set();
            release.Wait(TimeSpan.FromMinutes(1));
            return false;
        }, TimeSpan.FromSeconds(1));

        Assert.True(locator.LacksAssetsFile("A.csproj"));
        Assert.True(locator.LacksAssetsFile("B.csproj"));

        // The thread pool can start the evaluation after the limit has passed.
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, Volatile.Read(ref evaluated));
        release.Set();
    }

    [Fact]
    public void LacksAssetsFile_SameProjectTwice_EvaluatesItOnce()
    {
        var evaluated = 0;
        var locator = new RestoreOutputLocator(solutionPath: null, _ => { evaluated++; return false; }, TimeSpan.FromMinutes(1));

        Assert.False(locator.LacksAssetsFile("A.csproj"));
        Assert.False(locator.LacksAssetsFile("A.csproj"));

        Assert.Equal(1, evaluated);
    }
}
