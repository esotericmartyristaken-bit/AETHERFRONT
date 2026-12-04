using System.Reflection;
using System.Security.Cryptography;
using Aetherfront.Core;
using ApfNameRelease;
using Server.Plugin;

if (!OperatingSystem.IsWindows() || args.Length != 1 || Directory.Exists(args[0])) throw new ArgumentException("Use a new Windows fixture directory");
string root = Path.GetFullPath(args[0]), universe = Path.Combine(root, "Universe"), config = Path.Combine(root, "Config");
Directory.CreateDirectory(universe);
Directory.CreateDirectory(config);
string bindingPath = Path.Combine(universe, "IdentityBindings.json");
const string target = "FixturePilot", other = "FixturePilot2";
var game = typeof(LmpPlugin).Assembly;
var proof = game.GetType("LmpCommon.IdentityProof", true)!;
var bindings = game.GetType("Server.System.IdentityBindingStore", true)!;
object binding = Activator.CreateInstance(bindings, universe, config)!;
var authorize = bindings.GetMethod("AuthorizeAndPersist")!;
using var rsa = RSA.Create(2048);
using var alt = RSA.Create(2048);
string Public(RSA rsa) => (string)proof.GetMethod("ExportPublicKey")!.Invoke(null, [rsa])!;
string Id(string pub) => (string)proof.GetMethod("AccountId")!.Invoke(null, [pub])!;
var pub = Public(rsa);
var id = Id(pub);
var altPub = Public(alt);
var altId = Id(altPub);
bool Claim(string key, string account, string name) => (bool)authorize.Invoke(binding, [key, account, name, new Func<string, bool>(_ => false), null])!;
void Assert(bool ok, string check) { if (!ok) throw new InvalidOperationException(check); Console.WriteLine("PASS " + check); }
Assert(Claim(pub, id, target) && Claim(altPub, altId, other), "fixture identities reserved");
Assert(!Claim(altPub, altId, target), "other key cannot claim reserved name");
var world = new AetherfrontState();
world.Accounts.Add(new AetherfrontAccountRecord { AccountId = id, DisplayName = target });
world.Accounts.Add(new AetherfrontAccountRecord { AccountId = altId, DisplayName = other });
var progression = PersonalProgression.Ensure(world, id);
progression.Science = 654;
var original = File.ReadAllBytes(bindingPath);
var method = typeof(NameReleasePlugin).GetMethod("Release", BindingFlags.Static | BindingFlags.NonPublic)!;
var online = new List<(bool, string, string)>();
string Run(string account, bool check = false) =>
    (string)method.Invoke(null, [root,
        new NameReleasePlugin.Request(Guid.NewGuid().ToString("N"), target, account, Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(1), check),
        (Func<IEnumerable<(bool, string, string)>>)(() => online),
        (Func<Func<AetherfrontState, AetherfrontResult>, AetherfrontResult>)(f => f(world))])!;
Assert(Run(altId) == "binding-changed", "wrong account cannot release name");
online.Add((true, target, id));
Assert(Run(id) == "target-online-or-handshake-in-progress", "online owner rejected");
online.Clear();
online.Add((false, "", ""));
Assert(Run(id) == "target-online-or-handshake-in-progress", "pending handshake rejected");
online.Clear();
Assert(Run(id, true) == "eligible" && original.SequenceEqual(File.ReadAllBytes(bindingPath)), "verify is read-only");
online.Add((true, other, altId));
Assert(Run(id) == "released", "offline target can be released with another client online");
Assert(world.FindAccount(id).AccountId == id && world.FindAccount(id).DisplayName != target && progression.Science == 654 &&
       world.FindAccount(altId).DisplayName == other, "progress and neighboring identity unchanged");
Assert(Claim(altPub, altId, target), "new claimant can take released name without a server restart");
Assert(Run(id) == "binding-changed", "old release cannot remove new reservation");
