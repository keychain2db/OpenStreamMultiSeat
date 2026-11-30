using System.Security.Principal;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Local LSA ownership record for a dedicated account. The SID and password
/// are stored together; a legacy name-only password is not evidence of ownership.</summary>
internal static class IsolatedUserSecret
{
    /// <summary>Nombre del secreto: "L$" lo hace local (nunca sale del equipo ni se replica).</summary>
    internal static string KeyName(string username) => "L$OpenStreamMS_OwnedAccount_" + username.ToLowerInvariant();

    internal sealed class Ownership(SecurityIdentifier sid, string password)
    {
        internal SecurityIdentifier Sid { get; } = sid;
        internal string Password { get; } = password;
        internal bool Matches(SecurityIdentifier? actualSid) => actualSid is not null && Sid.Equals(actualSid);
    }

    internal static Ownership? TryGet(string username) => Parse(LsaPrivateData.Read(KeyName(username)));

    internal static Ownership? Parse(string? value)
    {
        if (value is null) return null;
        var fields = value.Split('\n');
        if (fields.Length != 3 || fields[0] != "1" || string.IsNullOrEmpty(fields[2]) ||
            fields[2].Length > 256 || fields[2].Any(char.IsControl))
            throw new InvalidOperationException("Invalid dedicated account ownership record.");
        var sid = new SecurityIdentifier(fields[1]);
        if (!sid.IsAccountSid() || sid.Value != fields[1])
            throw new InvalidOperationException("Invalid dedicated account ownership SID.");
        return new Ownership(sid, fields[2]);
    }

    internal static void Store(string username, SecurityIdentifier sid, string password)
    {
        var record = $"1\n{sid.Value}\n{password}";
        _ = Parse(record);
        LsaPrivateData.Write(KeyName(username), record);
    }

    internal static void Delete(string username) => LsaPrivateData.Delete(KeyName(username));
}
