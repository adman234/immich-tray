using System.Runtime.CompilerServices;

namespace ImmichTray.Tests;

internal static class TestSetup
{
    /// <summary>
    /// Runs before any test touches the app's code, so logs and files go to a separate "unittest"
    /// profile instead of the installed copy's folders.
    /// </summary>
    [ModuleInitializer]
    internal static void UseTestProfile() => Environment.SetEnvironmentVariable("IMMICHTRAY_PROFILE", "unittest");
}
