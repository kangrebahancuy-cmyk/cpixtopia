using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace PixelWorldsServer2
{
    /// <summary>
    /// Fix for the "Critical login error..." screen of the v103 **PC** client.
    ///
    /// The client keeps its Cognito identity in
    /// <c>HKCU\Software\Kukouri\Pixel Worlds</c> (value name
    /// <c>CognitoIdentity:IdentityId:us-east-1:b9d5be2b-..._h774736173</c>, REG_BINARY holding the
    /// UTF-8 identity + NUL). When that cached identity is empty, the client tries to resolve the
    /// identity pool on AWS, which no longer exists - the login coroutine throws before the client
    /// ever sends its <c>GPd</c> packet, so no server can answer it and the player sees
    /// "Critical login error...".
    ///
    /// Seeding a syntactically valid local identity makes the client skip that resolution and go
    /// straight to <c>GPd</c>; the server then creates/finds the account by that identity. Existing,
    /// non-empty identities are never overwritten, so real accounts keep working.
    ///
    /// The same fix exists in the reference source <c>example/fix-critical=login</c>
    /// (<c>ClientLoginCompatibility.cs</c>); this version also handles clients whose value name
    /// differs and can be turned off with <c>--no-client-identity</c>.
    /// </summary>
    internal static class ClientLoginCompatibility
    {
        private const string ClientRegistryPath = @"Software\Kukouri\Pixel Worlds";

        private const string CognitoIdentityPrefix = "CognitoIdentity:IdentityId:";

        /// <summary>Value name used by the v103 PC client of the reference sources.</summary>
        private const string KnownCognitoIdentityValueName =
            "CognitoIdentity:IdentityId:us-east-1:b9d5be2b-8fae-4bc6-8a4b-e35fab411d76_h774736173";

        /// <summary>Identity that is stored locally; it never leaves this machine.</summary>
        private const string LocalCognitoIdentity = "us-east-1:00000000-0000-0000-0000-000000000001";

        /// <summary>
        /// Seeds a local Cognito identity for the v103 PC client when its cached one is empty.
        /// Never throws and never overwrites a usable identity.
        /// </summary>
        public static void EnsureLocalClientIdentity()
        {
            if (!OperatingSystem.IsWindows())
            {
                Util.Log("Client login fix: not running on Windows, no client registry to check (skipped).");
                return;
            }

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ClientRegistryPath, true) ??
                                         Registry.CurrentUser.CreateSubKey(ClientRegistryPath, true))
                {
                    if (key == null)
                    {
                        Util.LogWarning("Client login fix: could not open HKCU\\" + ClientRegistryPath + ".");
                        return;
                    }

                    string[] allValues = key.GetValueNames();

                    if (allValues.Length > 0)
                    {
                        // Names only (never the values - one of them is the client's identity).
                        // They tell which client build is installed, which is what decides the
                        // protocol version the client expects.
                        Util.Log("Client login fix: the client registry holds these values: " +
                                 string.Join(", ", allValues));
                    }

                    List<string> valueNames = allValues
                        .Where(name => name != null &&
                                       name.StartsWith(CognitoIdentityPrefix, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (valueNames.Count == 0)
                    {
                        // No client identity stored yet (fresh client or a build with a different
                        // pool id): seed the value name the v103 client reads.
                        valueNames.Add(KnownCognitoIdentityValueName);
                    }

                    int seeded = 0;

                    foreach (string valueName in valueNames)
                    {
                        object current = key.GetValue(valueName);

                        if (!IsEmptyIdentity(current))
                        {
                            Util.Log($"Client login fix: '{valueName}' already holds a Cognito identity, left untouched.");
                            continue;
                        }

                        byte[] encoded = Encoding.UTF8.GetBytes(LocalCognitoIdentity + "\0");
                        key.SetValue(valueName, encoded, RegistryValueKind.Binary);

                        seeded++;
                        Util.Log($"Client login fix: stored a local Cognito identity in '{valueName}' " +
                                 $"(HKCU\\{ClientRegistryPath}).");
                    }

                    if (seeded > 0)
                    {
                        Util.Log("Client login fix: restart the Pixel Worlds client if it was already open, then log in again. " +
                                 "Disable this with --no-client-identity.");
                    }
                }
            }
            catch (Exception ex)
            {
                Util.LogWarning($"Client login fix failed ({ex.GetType().Name}: {ex.Message}). If the client still reports " +
                                "'Critical login error...', run scripts\\fix-client-login.bat or set the value manually " +
                                "(see docs/SETUP-WINDOWS.md section 8.2).");
            }
        }

        /// <summary>True when the stored identity carries no usable value.</summary>
        private static bool IsEmptyIdentity(object value)
        {
            if (value == null)
                return true;

            byte[] bytes = value as byte[];

            if (bytes != null)
                return bytes.Length == 0 || bytes.All(b => b == 0);

            string text = value as string;

            if (text != null)
                return text.Trim('\0', ' ').Length == 0;

            return false;
        }
    }
}
