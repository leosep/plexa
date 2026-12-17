using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Plexa.Application.Abstractions;
using Plexa.Domain.Entities;
using Plexa.Domain.Enums;
using Plexa.Infrastructure.Identity;

namespace Plexa.Infrastructure.Seed;

/// <summary>
/// Primer arranque en producción: crea el espacio de trabajo y su administrador a partir de
/// <c>Bootstrap__AdminEmail</c> y <c>Bootstrap__AdminPassword</c>. No hace nada si ya hay datos.
/// </summary>
public static class BootstrapAdmin
{
    public static async Task RunAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<PlexaDbContext>();
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Bootstrap");

        if (await db.Users.AnyAsync(ct))
        {
            return;
        }

        var configuration = sp.GetRequiredService<IConfiguration>();
        var email = configuration["Bootstrap:AdminEmail"]?.Trim();
        var password = configuration["Bootstrap:AdminPassword"];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("There are no users yet. Set Bootstrap__AdminEmail and Bootstrap__AdminPassword to create the first administrator.");
            return;
        }

        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var name in new[] { "Admin", "Member" })
        {
            if (!await roles.RoleExistsAsync(name))
            {
                EnsureSucceeded(await roles.CreateAsync(new IdentityRole<Guid> { Name = name }));
            }
        }

        var workspace = await db.Workspaces.FirstOrDefaultAsync(ct);
        if (workspace is null)
        {
            workspace = new Workspace
            {
                Name = configuration["Bootstrap:WorkspaceName"] is { Length: > 0 } workspaceName ? workspaceName : "Plexa",
                Plan = WorkspacePlan.Free,
                DefaultLocale = "en"
            };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(ct);
        }

        var admin = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            FullName = configuration["Bootstrap:AdminName"] is { Length: > 0 } adminName ? adminName : "Administrator",
            Role = WorkspaceRole.Admin,
            WorkspaceId = workspace.Id,
            CapacityHoursPerWeek = 40m,
            CreatedAt = sp.GetRequiredService<IClock>().UtcNow
        };

        EnsureSucceeded(await users.CreateAsync(admin, password));
        EnsureSucceeded(await users.AddToRoleAsync(admin, "Admin"));
        logger.LogInformation("First administrator created. Remove Bootstrap__AdminPassword from the configuration.");
    }

    private static void EnsureSucceeded(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                "Could not create the first administrator: " + string.Join(" ", result.Errors.Select(e => e.Description)));
        }
    }
}
