using System.Security.Claims;

namespace Sample.Services;

/// <summary>
/// Stands in for your app's accounts, and NOT how to do it: anyone could write one of these tokens. A real one comes from your
/// identity server, and the host checks its signature.
/// </summary>
public static class DemoAccounts
{
    public const string Guest = "guest";
    public const string Member = "member";
    public const string Admin = "admin";
    public static IReadOnlyList<string> Roles { get; } = [Admin, Member];

    /// <summary>
    /// The access token this device has - null for a guest, who isn't signed in
    /// </summary>
    public static string? CreateToken(string role, string name) => role == Guest ? null : $"demo:{role}:{name}";


    /// <summary>
    /// Who a token belongs to - null refuses it
    /// </summary>
    public static ClaimsPrincipal? Validate(string token)
    {
        var parts = token.Split(':', 3);
        if (parts is not ["demo", var role, var name] || !Roles.Contains(role) || String.IsNullOrWhiteSpace(name))
            return null;

        // the authentication type makes it count as signed in
        return new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", name), new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)],
            "Demo"
        ));
    }
}
