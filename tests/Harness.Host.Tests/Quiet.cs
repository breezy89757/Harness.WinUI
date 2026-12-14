// Harness.WinUI — Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace Harness.Host.Tests;

internal static class Quiet
{
    // Tests ask for approvals and finish jobs like the real thing; none of it belongs on the desktop of whoever runs them.
    [ModuleInitializer]
    internal static void NoNotifications() => Notifier.Muted = true;
}
