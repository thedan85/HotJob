using System.Text.Json;
using System.Text.RegularExpressions;

namespace hotjob.Tests;

public sealed class TrackedSecretsTests
{
    private static JsonElement Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hotjob.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "hotjob/appsettings.json")));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void TrackedConfig_HasNoSecrets()
    {
        var root = Root();
        var conn = root.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString() ?? "";
        var pwd = Regex.Match(conn, "Password=([^;]*)").Groups[1].Value;
        Assert.Equal("", pwd);

        Assert.Equal("", root.GetProperty("Jwt").GetProperty("SecretKey").GetString() ?? "");

        var seed = root.GetProperty("Seed");
        if (seed.TryGetProperty("Admins", out var admins))
            Assert.Equal(0, admins.GetArrayLength());
        if (seed.TryGetProperty("Demo", out var demo))
        {
            Assert.Equal("", demo.GetProperty("EmployerPassword").GetString() ?? "");
            Assert.Equal("", demo.GetProperty("CandidatePassword").GetString() ?? "");
        }
    }

    [Fact]
    public void DevelopmentConfig_HasNoSecrets()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hotjob.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "hotjob/appsettings.Development.json");
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.TryGetProperty("Jwt", out var jwt) && jwt.TryGetProperty("SecretKey", out var secret))
            Assert.Equal("", secret.GetString() ?? "");
        if (root.TryGetProperty("ConnectionStrings", out var conn)
            && conn.TryGetProperty("DefaultConnection", out var connStr))
        {
            var pwd = Regex.Match(connStr.GetString() ?? "", "Password=([^;]*)").Groups[1].Value;
            Assert.Equal("", pwd);
        }
    }
}
