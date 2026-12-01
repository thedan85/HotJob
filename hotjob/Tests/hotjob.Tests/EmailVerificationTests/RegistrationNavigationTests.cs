namespace hotjob.Tests.EmailVerificationTests;

public sealed class RegistrationNavigationTests
{
    [Fact]
    public void RegistrationRedirectsToFixedStatusFlagsAndLoginDoesNotEchoFlag()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hotjob.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var register = File.ReadAllText(Path.Combine(dir!.FullName, "hotjob/Components/Pages/RegisterPage/RegisterPage.razor"));
        var login = File.ReadAllText(Path.Combine(dir.FullName, "hotjob/Components/Pages/LoginPage.razor"));
        Assert.Contains("/login?checkEmail=1", register);
        Assert.Contains("/login?checkEmail=0", register);
        Assert.Contains("CheckEmail == \"1\"", login);
        Assert.Contains("CheckEmail == \"0\"", login);
        Assert.DoesNotContain("@CheckEmail", login);
    }
}
