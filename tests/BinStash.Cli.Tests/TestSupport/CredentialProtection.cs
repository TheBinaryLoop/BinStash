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

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BinStash.Cli.Auth;

namespace BinStash.Cli.Tests.TestSupport;

/// <summary>
/// Chooses how the credential store encrypts during tests. DPAPI is used wherever the account can
/// use it, so it stays covered; an account that cannot (a CI service account without a loaded user
/// profile) falls back to the portable path, since the tests are about the CLI, not DPAPI.
/// </summary>
internal static class CredentialProtection
{
    /// <summary>Whether this account can use DPAPI (Windows with a loaded user profile).</summary>
    public static bool DpapiUsable => Dpapi.Value;

    private static readonly Lazy<bool> Dpapi = new(static () =>
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        try
        {
            ProtectedData.Protect([1, 2, 3], null, DataProtectionScope.CurrentUser);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    });

    public static void UseWhatTheAccountSupports()
        => CredentialStore.UsePortableEncryption = !DpapiUsable;
}
