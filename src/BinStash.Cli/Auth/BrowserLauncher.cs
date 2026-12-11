// Copyright (C) 2025-2026  Lukas Eßmann
//
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BinStash.Cli.Auth;

internal static class BrowserLauncher
{
    /// <summary>
    /// Whether this session can plausibly show a browser at all. A Windows service or a Linux shell
    /// without a display has none; there, waiting for a sign-in that cannot happen only wastes the
    /// timeout. Best effort: true does not promise that opening one will work.
    /// </summary>
    public static bool IsAvailable()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Environment.UserInteractive;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return true;

        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
               || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
               || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BROWSER"));
    }
    /// <summary>
    /// Best effort. The URL is always printed as well, so a failure here only costs a copy-paste.
    /// Only ever called with an http(s) URL the CLI built itself.
    /// </summary>
    public static bool TryOpen(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return false;

        try
        {
            ProcessStartInfo startInfo;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                startInfo = new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true };
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                startInfo = new ProcessStartInfo("open", [uri.AbsoluteUri]);
            else
                startInfo = new ProcessStartInfo("xdg-open", [uri.AbsoluteUri]);

            using var process = Process.Start(startInfo);
            return process is not null || startInfo.UseShellExecute;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
