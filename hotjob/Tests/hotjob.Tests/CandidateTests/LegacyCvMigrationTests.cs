namespace hotjob.Tests.CandidateTests;

public sealed class LegacyCvMigrationTests
{
    [Fact]
    public void SameLengthDifferentBytes_ThrowsAndKeepsLegacyAndDestination()
    {
        using var dirs = new MigrationDirs();
        var legacyBytes = System.Text.Encoding.ASCII.GetBytes("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        var destBytes = System.Text.Encoding.ASCII.GetBytes("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
        File.WriteAllBytes(dirs.LegacyFile, legacyBytes);
        File.WriteAllBytes(dirs.DestFile, destBytes);

        Assert.Throws<InvalidOperationException>(() => LegacyCvMigrator.Migrate(dirs.LegacyRoot, dirs.PrivateRoot));

        Assert.True(File.Exists(dirs.LegacyFile));
        Assert.Equal(legacyBytes, File.ReadAllBytes(dirs.LegacyFile));
        Assert.Equal(destBytes, File.ReadAllBytes(dirs.DestFile));
    }

    [Fact]
    public void SameBytes_RemovesLegacyCopyAndKeepsDestination()
    {
        using var dirs = new MigrationDirs();
        var bytes = System.Text.Encoding.ASCII.GetBytes("%PDF-same-content-same-content");
        File.WriteAllBytes(dirs.LegacyFile, bytes);
        File.WriteAllBytes(dirs.DestFile, bytes);

        LegacyCvMigrator.Migrate(dirs.LegacyRoot, dirs.PrivateRoot);

        Assert.False(File.Exists(dirs.LegacyFile));
        Assert.Equal(bytes, File.ReadAllBytes(dirs.DestFile));
    }

    [Fact]
    public void MissingDestination_MovesLegacyFile()
    {
        using var dirs = new MigrationDirs();
        var bytes = System.Text.Encoding.ASCII.GetBytes("%PDF-moved");
        File.WriteAllBytes(dirs.LegacyFile, bytes);

        LegacyCvMigrator.Migrate(dirs.LegacyRoot, dirs.PrivateRoot);

        Assert.False(File.Exists(dirs.LegacyFile));
        Assert.Equal(bytes, File.ReadAllBytes(dirs.DestFile));
    }

    private sealed class MigrationDirs : IDisposable
    {
        public string LegacyRoot { get; } = Path.Combine(Path.GetTempPath(), "hotjob-migrate-" + Guid.NewGuid().ToString("N"), "legacy");
        public string PrivateRoot { get; } = Path.Combine(Path.GetTempPath(), "hotjob-migrate-" + Guid.NewGuid().ToString("N"), "private");
        public string LegacyFile => Path.Combine(LegacyRoot, "1", "cv.pdf");
        public string DestFile => Path.Combine(PrivateRoot, "1", "cv.pdf");

        public MigrationDirs()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LegacyFile)!);
            Directory.CreateDirectory(Path.GetDirectoryName(DestFile)!);
        }

        public void Dispose()
        {
            var root = Path.GetDirectoryName(LegacyRoot)!;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            var privateParent = Path.GetDirectoryName(PrivateRoot)!;
            if (Directory.Exists(privateParent)) Directory.Delete(privateParent, recursive: true);
        }
    }
}
