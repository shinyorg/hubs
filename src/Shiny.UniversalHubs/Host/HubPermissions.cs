using System.ComponentModel;

namespace Shiny.UniversalHubs;

/// <summary>
/// Who may call a hub method, or any method of a hub. On the hub class, never on the contract. With several, all of them hold,
/// the class's too.
/// <code>
/// [HubRequires("chat.kick")]          // a permission: asks the app (server.Authorize(...))
/// public Task Kick(string userId) { ... }
///
/// [HubRequires(Role = "admin")]       // a role of Context.User
/// public Task Close() { ... }
/// </code>
/// The source generator reads this; nothing does at runtime. A client that may not is told so, with
/// <see cref="HubRemoteException.NotAllowed"/>. Who gets in at all is up to <c>Accept</c>, <c>RequireUser</c> and the like.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class HubRequiresAttribute : Attribute
{
    public HubRequiresAttribute() { }
    public HubRequiresAttribute(string permission) => this.Permission = permission;

    /// <summary>
    /// What <see cref="IHubAuthorizer"/> is asked for
    /// </summary>
    public string? Permission { get; }

    /// <summary>
    /// A role <c>Context.User</c> has to be in - so nobody without a user gets through
    /// </summary>
    public string? Role { get; set; }
}


/// <summary>
/// The app's say over what a client may do: whether it has a permission a method asks for with <see cref="HubRequiresAttribute"/>
/// </summary>
public interface IHubAuthorizer
{
    /// <summary>
    /// Asked for every call, so remember what takes long to find out. A failure refuses the call.
    /// </summary>
    ValueTask<bool> IsAllowed(HubFilterContext context, string permission, CancellationToken cancellationToken);
}


/// <summary>
/// What a method asks of its caller - for generated code
/// </summary>
/// <param name="Permission">See <see cref="HubRequiresAttribute.Permission"/></param>
/// <param name="Role">See <see cref="HubRequiresAttribute.Role"/></param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record HubRequirement(string? Permission, string? Role);


internal sealed class DelegateHubAuthorizer(Func<HubFilterContext, string, CancellationToken, ValueTask<bool>> isAllowed) : IHubAuthorizer
{
    public ValueTask<bool> IsAllowed(HubFilterContext context, string permission, CancellationToken cancellationToken) => isAllowed(context, permission, cancellationToken);
}


/// <summary>
/// Checks what methods require, before any of the app's filters
/// </summary>
internal sealed class HubPermissionFilter(Func<string, IReadOnlyList<HubRequirement>> requirements, Func<IHubAuthorizer?> authorizer) : IHubFilter
{
    public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
    {
        foreach (var requirement in requirements(context.Method))
        {
            var allowed = requirement.Role == null || context.User?.IsInRole(requirement.Role) == true;
            if (allowed && requirement.Permission is { } permission)
                allowed = authorizer() is { } app && await app.IsAllowed(context, permission, context.CancellationToken).ConfigureAwait(false);

            if (!allowed)
                throw new HubRemoteException(HubRemoteException.NotAllowed, $"You aren't allowed to call {context.Method}");
        }
        await next(context).ConfigureAwait(false);
    }
}
