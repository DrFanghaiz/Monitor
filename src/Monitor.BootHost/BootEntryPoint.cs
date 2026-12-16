using System.IO;
using System.Reflection;

namespace Monitor.BootHost;

internal static class BootEntryPoint
{
    public static MethodInfo? Find(string assemblyPath) => Find(() => Assembly.LoadFrom(assemblyPath));

    internal static MethodInfo? Find(Func<Assembly> load)
    {
        try
        {
            return load().GetType("Monitor.App.Services.BootStatusService")?
                .GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException
            or TypeLoadException or ReflectionTypeLoadException)
        {
            return null;
        }
    }
}
