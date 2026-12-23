using System.IO;
using System.Linq;

namespace ChronosHistoryVS
{
    // Minimal version: files whose content must never leave the machine.
    internal static class ExclusionPolicy
    {
        private static readonly string[] Names = { ".env", "secrets.json", ".npmrc", ".netrc", "credentials", "id_rsa", "id_ed25519", "id_ecdsa" };
        private static readonly string[] Extensions = { ".pem", ".key", ".pfx", ".p12", ".snk", ".keystore" };

        public static bool IsSecretFile(string path)
        {
            string name = Path.GetFileName((path ?? "").Replace('\\', '/')).ToLowerInvariant();
            return Names.Contains(name) || name.StartsWith(".env.") || name.EndsWith(".secrets.json")
                || Extensions.Contains(Path.GetExtension(name));
        }
    }
}
