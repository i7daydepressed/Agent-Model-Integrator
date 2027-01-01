using System.Security.Cryptography;
using System.Text;

namespace Ami.Dto;

internal sealed record ProviderBinding(Guid Revision, ActionGrant[] Grants, KeyProviderConfig? Custom = null) {
    // связка подтверждает редакцию и адрес, файл настроек не может переназначить ключ
    internal string Prefix(string providerId) {
        string revision = Revision.ToString("N");
        if (Custom is null) {
            return revision + ".";
        }
        string identity = string.Join('\n', providerId, revision, Custom.Name, Custom.Address, Custom.ManualModel);
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return Convert.ToHexStringLower(digest.AsSpan(0, 16)) + ".";
    }
}
