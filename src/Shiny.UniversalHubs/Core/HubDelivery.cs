namespace Shiny.UniversalHubs;

/// <summary>
/// What happens to a one-way call or a push when the link can't keep up. Set it with <see cref="HubDeliveryAttribute"/>.
/// </summary>
public enum HubDelivery
{
    /// <summary>
    /// Everything arrives, in the order it was sent, and pushes missed during a short drop are replayed - the default. For
    /// things that happened: a chat message, a score, a shot.
    /// </summary>
    Reliable = 0,

    /// <summary>
    /// Only the newest matters: it replaces one with the same key that hasn't been sent yet, and is never replayed after a
    /// drop. For state: a position, an input. Send events that must not be lost as <see cref="Reliable"/>.
    /// It may arrive before or after a reliable message sent around the same time, so put a tick number in the value.
    /// </summary>
    Latest = 1,

    /// <summary>
    /// May be lost. The same as <see cref="Latest"/> on every transport today; one that can send datagrams may use them.
    /// </summary>
    Unreliable = 2
}


/// <summary>
/// How a one-way call (a <c>void</c> contract method) or an event travels. Read by the source generator, never at runtime.
/// <code>
/// [HubDelivery(HubDelivery.Latest)] void Steer(Steering input);
/// [HubDelivery(HubDelivery.Latest, Key = 0)] event Action&lt;int, PlayerState&gt; Moved;
/// </code>
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Event, Inherited = false)]
public sealed class HubDeliveryAttribute(HubDelivery delivery) : Attribute
{
    public HubDelivery Delivery { get; } = delivery;

    /// <summary>
    /// The argument (from 0) whose value tells one state from another, eg. a player's id: a newer value then only replaces an
    /// unsent one for the same player. A number, string, enum or Guid. Leave it out when there is only one state.
    /// </summary>
    public int Key { get; set; } = -1;
}


/// <summary>
/// How one message travels
/// </summary>
/// <param name="Delivery">What happens to it when the link can't keep up</param>
/// <param name="Key">With <see cref="HubDelivery.Latest"/>, the state it is a value of - beside its method or event name</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public readonly record struct HubMessageDelivery(HubDelivery Delivery, object? Key = null)
{
    /// <summary>
    /// A newer message may take its place
    /// </summary>
    public bool IsReplaceable => this.Delivery != HubDelivery.Reliable;
}
