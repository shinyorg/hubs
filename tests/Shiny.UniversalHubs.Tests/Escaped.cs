using System.Collections.Concurrent;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// What the library let out into a radio's callback. On a device that is a native callback, and the end of the app - the fake
/// radios go on and keep it here instead.
/// </summary>
static class Escaped
{
    public static ConcurrentQueue<Exception> All { get; } = new();

    public static void Watch(Action callback)
    {
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            All.Enqueue(ex);
        }
    }
}
