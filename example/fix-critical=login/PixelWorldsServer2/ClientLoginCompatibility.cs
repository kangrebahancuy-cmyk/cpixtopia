using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using System.Text;

namespace PixelWorldsServer2;

/// <summary>
/// The v103 client tries to resolve a Cognito identity pool that no longer exists
/// when its cached identity is empty. That failure makes the client stop with
/// "Critical login error" before it sends GPd, so login never reaches this server.
/// Seed the client's cached local identity on Windows; an existing non-empty value
/// is never overwritten.
/// </summary>
internal static class ClientLoginCompatibility
{
    private const string ClientRegistryPath = @"Software\Kukouri\Pixel Worlds";
    private const string CognitoIdentityValueName =
        "CognitoIdentity:IdentityId:us-east-1:b9d5be2b-8fae-4bc6-8a4b-e35fab411d76_h774736173";
    private const string LocalCognitoIdentity = "us-east-1:00000000-0000-0000-0000-000000000001";

    public static void EnsureLocalClientIdentity(ILogger logger)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ClientRegistryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(ClientRegistryPath, writable: true);
            if (key is null)
            {
                return;
            }

            object? currentValue = key.GetValue(CognitoIdentityValueName);
            if (!IsEmptyIdentity(currentValue))
            {
                return;
            }

            byte[] encoded = Encoding.UTF8.GetBytes(LocalCognitoIdentity + "\0");
            key.SetValue(CognitoIdentityValueName, encoded, RegistryValueKind.Binary);
            logger.LogInformation(
                "Configured local client Cognito identity for offline login. Restart the Pixel Worlds client if it was already open.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not configure the local Pixel Worlds client identity. If the client reports 'Critical login error', set {ValueName} under HKCU\\{RegistryPath}.",
                CognitoIdentityValueName,
                ClientRegistryPath);
        }
    }

    private static bool IsEmptyIdentity(object? value)
    {
        return value switch
        {
            null => true,
            byte[] bytes => bytes.Length == 0 || bytes.All(b => b == 0),
            string text => string.IsNullOrWhiteSpace(text) || text.Trim('\0', ' ').Length == 0,
            _ => false
        };
    }
}
