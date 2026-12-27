using System.Linq;
using System.Security.Claims;
using HedgehogPanel.Application.Repositories;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// Whether a member of the admin group has the rights of an administrator. The session cookie says
/// who is a member; when the panel requires two-factor authentication of administrators, those without
/// it lose the role again on every request, before anything asks for it. That way a change of the
/// setting, or of the account, counts from the next request on, and there is one place that decides.
/// </summary>
public static class AdministratorRights
{
    public const string Role = "Admin";

    /// <summary>In place of the role: what a member of the admin group has whose rights are withheld.</summary>
    public const string WithheldClaimType = "admin_rights_withheld";

    public static bool AreWithheld(IPanelSettings settings, AccountSessionState account) =>
        account.IsAdmin && account.TwoFactorId is null && settings.TwoFactorRequiredForAdmins;

    /// <summary>The same user without the role.</summary>
    public static ClaimsPrincipal Withhold(ClaimsPrincipal user)
    {
        var claims = user.Claims.Where(c => c.Type != ClaimTypes.Role).Append(new Claim(WithheldClaimType, "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, user.Identity?.AuthenticationType));
    }
}
