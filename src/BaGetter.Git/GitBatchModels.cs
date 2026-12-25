using System.Collections.Generic;

namespace BaGetter.Git;

/// <summary>A changed path in the target commit; a null SHA denotes a removal.</summary>
public sealed record GitBlobChange(string Path, string BlobSha);

/// <summary>When IsFull is true the baseline is unavailable and Changes contains the entire target tree.</summary>
public sealed record GitBlobDiff(bool IsFull, IReadOnlyList<GitBlobChange> Changes);
