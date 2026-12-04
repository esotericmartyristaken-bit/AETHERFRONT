using System.Collections;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aetherfront.Core;
using Server.Aetherfront;
using Server.Client;
using Server.Log;
using Server.Plugin;

namespace ApfNameRelease;

[SupportedOSPlatform("windows")]
public sealed class NameReleasePlugin : LmpPlugin
{
    private static readonly Regex Name = new(@"\A[A-Za-z0-9_-]{1,15}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Account = new(@"\Akey-[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex RequestId = new(@"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant);
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Assembly ServerAssembly = typeof(LmpPlugin).Assembly;
    private static readonly Type Bindings = ServerAssembly.GetType("Server.System.IdentityBindingStore", true)!;
    private static readonly Type Handshake = ServerAssembly.GetType("Server.System.HandshakeSystem", true)!;
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private readonly string root = Path.GetFullPath(AppContext.BaseDirectory);
    private string? inbox;
    private DateTimeOffset nextPoll;

    public sealed record Request(string Id, string PlayerName, string AccountId, int ServerPid, DateTimeOffset ExpiresUtc, bool CheckOnly);

    public override void OnServerStart()
    {
        try
        {
            var parent = Path.Combine(root, "Aetherfront");
            CheckNotLink(root);
            CheckNotLink(parent);
            var dir = new DirectoryInfo(Path.Combine(parent, "NameRelease"));
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(SystemSid);
            foreach (var sid in new[] { SystemSid, AdminSid })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            if (!dir.Exists) dir.Create(security);
            CheckNotLink(dir.FullName);
            var acl = dir.GetAccessControl();
            if (!acl.AreAccessRulesProtected || !Trusted(acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier) ||
                acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .Any(r => r.AccessControlType == AccessControlType.Allow && !Trusted((SecurityIdentifier)r.IdentityReference)))
                throw new InvalidOperationException("Name release inbox is not operator-private.");
            inbox = dir.FullName;
            LunaLog.Normal("[NameRelease] Protected operator command ready");
        }
        catch { LunaLog.Warning("[NameRelease] Disabled: private inbox or shipping API unavailable"); }
    }

    public override void OnUpdate()
    {
        var now = DateTimeOffset.UtcNow;
        if (inbox == null || now < nextPoll) return;
        nextPoll = now.AddSeconds(2);
        try
        {
            CheckNotLink(inbox);
            var requestPath = Directory.EnumerateFiles(inbox, "request-*.json").FirstOrDefault();
            if (requestPath == null) return;
            var id = Path.GetFileNameWithoutExtension(requestPath).Substring("request-".Length);
            if (!RequestId.IsMatch(id)) return;
            var claimed = Path.Combine(inbox, "claimed-" + id + ".json");
            var result = Path.Combine(inbox, "result-" + id + ".json");
            File.Move(requestPath, claimed, false);
            string code;
            try
            {
                CheckNotLink(claimed);
                using var file = new FileStream(claimed, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length > 2048) throw new InvalidDataException();
                var request = JsonSerializer.Deserialize<Request>(file);
                if (request == null || request.Id != id || request.ServerPid != Environment.ProcessId ||
                    request.ExpiresUtc < now || request.ExpiresUtc > now.AddMinutes(5))
                    code = "request-expired-or-wrong-process";
                else code = Release(root, request, ReadConnections, AetherfrontServerSystem.Execute);
            }
            catch { code = "operator-review-required"; }
            var receipt = result + ".tmp";
            using (var output = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new { id, code, serverPid = Environment.ProcessId, observedAtUtc = DateTimeOffset.UtcNow });
                output.Flush(true);
            }
            File.Move(receipt, result, false);
            LunaLog.Normal("[NameRelease] " + id + ": " + code);
        }
        catch { LunaLog.Warning("[NameRelease] Operator inbox error; no automatic replay"); }
    }

    private static bool Trusted(SecurityIdentifier? sid) => sid != null && (sid.Equals(SystemSid) || sid.Equals(AdminSid));
    private static void CheckNotLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse point.");
    }
    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static object Field(Type t, string name) => t.GetField(name, Any)!.GetValue(null)!;
    private static object Property(object record, string name) => record.GetType().GetProperty(name, Any)!.GetValue(record)!;
    private static IList Rows(object document) => (IList)Property(document, "Accounts");
    private static IList<string> Names(object row) => (IList<string>)Property(row, "PlayerNames");
    private static string Key(object row) => (string)Property(row, "AccountId");
    private static IEnumerable<(bool authenticated, string name, string id)> ReadConnections() =>
        ClientRetriever.GetClients().Select(c => (c.Authenticated, c.PlayerName, c.AetherfrontAccountId));

    internal static string Release(string serverRoot, Request r,
        Func<IEnumerable<(bool authenticated, string name, string id)>> connections,
        Func<Func<AetherfrontState, AetherfrontResult>, AetherfrontResult> execute)
    {
        if (r.PlayerName == null || r.AccountId == null || !Name.IsMatch(r.PlayerName) || !Account.IsMatch(r.AccountId))
            return "invalid-target";
        string retired = "retired_" + r.AccountId.Substring(4, 7);
        if (Equal(retired, r.PlayerName)) return "invalid-target";
        var universe = Path.Combine(serverRoot, "Universe");
        var config = Path.Combine(serverRoot, "Config");
        var read = Bindings.GetMethod("Read", Any)!;
        var write = Bindings.GetMethod("Write", Any)!;
        object store = Activator.CreateInstance(Bindings, Any, null, new object[] { universe, config }, null)!;
        lock (Field(Handshake, "CompletionGate"))
        lock (Field(Bindings, "Gate"))
        {
            if (connections().Any(c => !c.authenticated || Equal(c.name, r.PlayerName) || Equal(c.id, r.AccountId)))
                return "target-online-or-handshake-in-progress";
            var binding = read.Invoke(null, new object[] { Path.Combine(universe, "IdentityBindings.json") })!;
            var all = Rows(binding).Cast<object>().ToArray();
            var target = all.Where(x => Names(x).Any(n => Equal(n, r.PlayerName))).ToArray();
            if (target.Length == 0) return "name-not-reserved";
            if (target.Length != 1 || !string.Equals(Key(target[0]), r.AccountId, StringComparison.Ordinal) ||
                Names(target[0]).Count(n => Equal(n, r.PlayerName)) != 1)
                return "binding-changed";
            if (all.Any(x => Names(x).Any(n => Equal(n, retired)))) return "retirement-name-collision";
            var enrollment = read.Invoke(null, new object[] { Path.Combine(config, "IdentityEnrollments.json") })!;
            if (Rows(enrollment).Cast<object>().Any(x => Equal(Key(x), r.AccountId) || Names(x).Any(n => Equal(n, r.PlayerName) || Equal(n, retired))))
                return "operator-enrollment-protected";
            // A legacy name-keyed record must never become visible to a new claimant.
            foreach (var rootName in new[] { "Scenarios", "Crafts", "Players", "PlayerTokens" })
            {
                var path = Path.Combine(universe, rootName);
                if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path)
                    .Any(p => Equal(Path.GetFileNameWithoutExtension(p), r.PlayerName)))
                    return "legacy-name-data-protected";
            }
            var result = execute(state =>
            {
                var record = state.FindAccount(r.AccountId);
                if (record == null || record.Suspended || state.ModeratorAccountIds.Any(id => Equal(id, r.AccountId)))
                    return AetherfrontResult.Reject(state.Revision, "account-missing-or-protected");
                if (state.Accounts.Any(a => !Equal(a.AccountId, r.AccountId) && (Equal(a.DisplayName, retired) || Equal(a.DisplayName, r.PlayerName))))
                    return AetherfrontResult.Reject(state.Revision, "display-name-conflict");
                if (r.CheckOnly || !Equal(record.DisplayName, r.PlayerName))
                    return AetherfrontResult.Reject(state.Revision, "eligible");
                record.DisplayName = retired;
                state.Revision = checked(state.Revision + 1);
                return AetherfrontResult.Success(state.Revision);
            });
            if (!result.Accepted && result.ReasonCode != "eligible") return result.ReasonCode;
            if (r.CheckOnly) return "eligible";
            // Commit the world display first. If the binding write fails, the
            // name stays reserved and the same operator request can be retried.
            var aliases = Names(target[0]);
            aliases.Remove(aliases.Single(n => Equal(n, r.PlayerName)));
            if (aliases.Count == 0) aliases.Add(retired);
            write.Invoke(store, new[] { binding });
            var check = read.Invoke(null, new object[] { Path.Combine(universe, "IdentityBindings.json") })!;
            return Rows(check).Cast<object>().Any(x => Names(x).Any(n => Equal(n, r.PlayerName)))
                ? "binding-readback-failed" : "released";
        }
    }
}
