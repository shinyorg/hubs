using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Media;
using Microsoft.Maui.Networking;
using Microsoft.Maui.Storage;

namespace Sample.MacOS;

/// <summary>
/// maui-labs' AddMacOSEssentials only registers Essentials in DI on .NET 11 (since preview.16): MAUI's statics -
/// FileSystem, Preferences, DeviceInfo, MediaPicker.Default... - are left on the portable build and throw
/// NotImplementedInReferenceAssemblyException. The phone app's code, linked here, uses those statics (some before the
/// app is built), so this does what maui-labs still does on .NET 10: create each registered implementation once, keep
/// that instance in DI and hand it to the static.
/// </summary>
static class StaticEssentials
{
    public static MauiAppBuilder UseStaticEssentials(this MauiAppBuilder builder)
    {
        Set<IFileSystem>(builder.Services, typeof(FileSystem));
        Set<IPreferences>(builder.Services, typeof(Preferences));
        Set<ISecureStorage>(builder.Services, typeof(SecureStorage));
        Set<IFilePicker>(builder.Services, typeof(FilePicker));
        Set<IAppInfo>(builder.Services, typeof(AppInfo));
        Set<ILauncher>(builder.Services, typeof(Launcher));
        Set<IBrowser>(builder.Services, typeof(Browser));
        Set<IDeviceInfo>(builder.Services, typeof(DeviceInfo));
        Set<IDeviceDisplay>(builder.Services, typeof(DeviceDisplay));
        Set<IClipboard>(builder.Services, typeof(Clipboard));
        Set<IShare>(builder.Services, typeof(Share));
        Set<IMediaPicker>(builder.Services, typeof(MediaPicker));
        Set<IConnectivity>(builder.Services, typeof(Connectivity));
        return builder;
    }


    static void Set<T>(
        IServiceCollection services,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicMethods)] Type facade
    ) where T : class
    {
        var registration = services.LastOrDefault(x => x.ServiceType == typeof(T) && !x.IsKeyedService)
            ?? throw new InvalidOperationException($"{typeof(T).Name} isn't registered - call AddMacOSEssentials() first");

        var implementation = (T)(registration.ImplementationInstance
            ?? Activator.CreateInstance(registration.ImplementationType
                ?? throw new InvalidOperationException($"{typeof(T).Name} is registered with a factory")))!;

        services.Remove(registration);
        services.AddSingleton(implementation);

        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var setter = facade.GetMethod("SetDefault", flags, [typeof(T)])
            ?? facade.GetMethod("SetCurrent", flags, [typeof(T)])
            ?? throw new MissingMethodException(facade.FullName, "SetDefault/SetCurrent");
        setter.Invoke(null, [implementation]);
    }
}
