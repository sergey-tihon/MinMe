using TUnit.Assertions;
using TUnit.Core;

namespace MinMe.Tests.RepoTests;

public class OptimizeResultTests
{
    [Test]
    public async Task CompressionUsesFractionalDivisionAndHandlesZeroBaseline()
    {
        var fractional = new OptimizeResult { FileSizeBefore = 3, FileSizeAfter = 2 };
        var empty = new OptimizeResult { FileSizeBefore = 0, FileSizeAfter = 2 };

        await Assert.That(fractional.Compression).IsEqualTo(100.0 / 3);
        await Assert.That(empty.Compression).IsEqualTo(0.0);
    }
}
