using System.Security.Claims;
using hotjob.Controllers;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Tests;

public sealed class ProfileEmailReadOnlyTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ChangedEmailIsRejectedWithoutChangingIdentity_OtherFieldsRemainEditable(
        bool confirmed, bool throughController)
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("original@example.test");
        user.EmailConfirmed = confirmed;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        fx.Db.Candidates.Add(new Candidate { UserId = user.Id, FullName = "Original Name" });
        await fx.Db.SaveChangesAsync();
        var controller = new AccountController(fx.Service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, user.Id)], "test"))
                }
            }
        };
        var request = new UpdateProfileRequest { Email = "typo@example.test", FullName = "Rejected Name" };
        if (throughController)
        {
            var response = Assert.IsType<BadRequestObjectResult>(
                await controller.UpdateProfile(request, CancellationToken.None));
            Assert.Contains("Changing email is not available yet",
                Assert.IsAssignableFrom<IReadOnlyList<string>>(response.Value));
        }
        else
        {
            var response = await fx.Service.UpdateProfileAsync(user.Id, request);
            Assert.False(response.Success);
            Assert.Contains("Changing email is not available yet", response.Errors);
        }

        // Read from the store, rather than relying on a tracked entity.
        fx.Db.ChangeTracker.Clear();
        var unchanged = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.Equal("original@example.test", unchanged!.Email);
        Assert.Equal("original@example.test", unchanged.UserName);
        Assert.Equal(confirmed, unchanged.EmailConfirmed);
        Assert.Equal("Original Name", (await fx.Service.GetProfileAsync(user.Id)).Data!.Candidate!.FullName);

        var edit = new UpdateProfileRequest
        {
            Email = "original@example.test", FullName = "Updated Name", Address = "Updated Address"
        };
        if (throughController)
            Assert.IsType<OkObjectResult>(await controller.UpdateProfile(edit, CancellationToken.None));
        else
            Assert.True((await fx.Service.UpdateProfileAsync(user.Id, edit)).Success);
        fx.Db.ChangeTracker.Clear();
        var profile = (await fx.Service.GetProfileAsync(user.Id)).Data!;
        Assert.Equal("Updated Name", profile.Candidate!.FullName);
        Assert.Equal("Updated Address", profile.Candidate.Address);
        Assert.Equal(confirmed, profile.EmailConfirmed);
        Assert.Equal("original@example.test", profile.Email);
        Assert.Equal("original@example.test", (await fx.UserManager.FindByIdAsync(user.Id))!.UserName);
    }

    [Fact]
    public void ProfileEmailIsReadOnlyWithExplanationAndExcludedFromSave()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "hotjob.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root!.FullName, "hotjob/Components/Pages/Profile.razor"));
        Assert.Contains("readonly", source);
        Assert.DoesNotContain("Changing email is not available yet", source);
        Assert.Contains("result.Data.EmailConfirmed", source);
        Assert.Contains("account recovery", source);
        Assert.Contains("href=\"/profile#change-email\"", source);
        Assert.Contains("<ChangeEmailSection", source);
        Assert.DoesNotContain("Email = profileForm.Email,", source);
        Assert.DoesNotContain("@bind-Value=\"profileForm.Email\"", source);
    }
}
