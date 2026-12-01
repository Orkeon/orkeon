using Orkeon.Analysis.Abstractions.Models;

namespace Orkeon.Analysis.Tests.Doubles;

/// <summary>A progress sink that fails on <see cref="IndexBuildPhase.Done"/>, to prove it cannot hide a build failure.</summary>
public sealed class ThrowingOnDoneIndexBuildProgress : IProgress<IndexBuildProgress>
{
    public void Report(IndexBuildProgress value)
    {
        if (value.Phase == IndexBuildPhase.Done) throw new InvalidOperationException("sink failure");
    }
}
