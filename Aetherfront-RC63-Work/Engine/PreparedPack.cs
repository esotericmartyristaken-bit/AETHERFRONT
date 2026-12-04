using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using ApfCore;

namespace KesasInstall
{
    // Extraction is performed in private staging while the game remains open.
    // A second process locks and verifies those bytes before authorizing exit.
    public sealed class PreparedPackage
    {
        public string Id { get; set; }
        public string ArchiveSha256 { get; set; }
        public string Root { get; set; }
        public List<ApfFileState> Files { get; set; }
    }
    public sealed class PreparedReceipt
    {
        public string Authorization { get; set; }
        public string DataDirectory { get; set; }
        public string BundledClientSha256 { get; set; }
        public string DuplicateClientSha256 { get; set; }
        public List<PreparedPackage> Packages { get; set; }
        public List<PreparedPackage> RetainedPackages { get; set; }
        public string PreviousClientManifestJson { get; set; }
    }
    public sealed class PreparedEnvelope
    {
        public string Payload { get; set; }
        public string Mac { get; set; }
    }
    public static class PreparedPack
    {
        private static readonly List<FileStream> locks = new List<FileStream>();
        private static readonly Dictionary<string,FileStream> fileLocks = new Dictionary<string,FileStream>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string,SafeFileHandle> directoryLocks = new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        private static PreparedReceipt active;
        private static ApfSyncTransaction transaction;
        private static string preparedData;
        private static ApfClientUpdateTransaction bundledClient;
        private static string duplicateClient;
        private static Dictionary<string,ApfClientUpdateFile> previousClient;
        private static readonly Dictionary<string,List<ApfFileState>> unmodifiedFiles=new Dictionary<string,List<ApfFileState>>(StringComparer.OrdinalIgnoreCase);
        public static void Prepare(ApfSyncTransaction value,string requestPath,Action<string> progress,Func<bool> canceled)
        { Prepare(value,requestPath,progress,canceled,null,null); }
        public static void Prepare(ApfSyncTransaction value,string requestPath,Action<string> progress,Func<bool> canceled,List<PreparedPackage> retained,ApfClientUpdateManifest previousManifest)
        {
            string root=Path.GetFullPath(value.GameRoot);
            // Keep extraction close to the game root. Nesting beneath the long
            // transaction path exceeds MAX_PATH for otherwise valid mod files.
            string relative="APF/p/"+Guid.NewGuid().ToString("N").Substring(0,12)+"/GameData";
            string data=Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar));
            ApfPaths.EnsureNoReparsePoints(root,data);
            if(Directory.Exists(data))throw new InvalidDataException("Prepared installation directory already exists.");
            Directory.CreateDirectory(data);
            var receipt=new PreparedReceipt{Authorization=value.Authorization,DataDirectory=relative,Packages=new List<PreparedPackage>(),RetainedPackages=retained,PreviousClientManifestJson=previousManifest?.ToJson()};
            string clientPath=requestPath+".client";
            ApfPaths.EnsureNoReparsePoints(root,clientPath);
            if(File.Exists(clientPath)){if(new FileInfo(clientPath).Length>16L*1024*1024)throw new InvalidDataException("Bundled client request is too large.");receipt.BundledClientSha256=ApfJson.Sha256File(clientPath);}
            string duplicateMarker=requestPath+".duplicate";
            ApfPaths.EnsureNoReparsePoints(root,duplicateMarker);
            if(File.Exists(duplicateMarker)) {
                string duplicate=Path.Combine(root,"Resources","GameData","LunaMultiplayer","Plugins","LmpClient.dll");
                ApfPaths.EnsureNoReparsePoints(root,duplicate);
                if(!File.Exists(duplicate))throw new InvalidDataException("Approved duplicate multiplayer client is missing.");
                receipt.DuplicateClientSha256=ApfJson.Sha256File(duplicate);
            }
            var extract=typeof(ApfArchiveInstaller).GetMethod("ExtractPackage",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public);
            if(extract==null)throw new MissingMethodException("Package extraction entry point is missing.");
            int index=0;
            foreach(var staged in value.Packages) {
                if(canceled())throw new OperationCanceledException();
                progress("Preparing package "+(++index)+" / "+value.Packages.Count+": "+ApfPaths.PackageRoot(staged.Package));
                try{extract.Invoke(null,new object[]{staged.ArchivePath,staged.Package,data});}
                catch(TargetInvocationException error){throw error.InnerException??error;}
                string packageRelative=ApfPaths.PackageRoot(staged.Package);
                receipt.Packages.Add(new PreparedPackage{Id=staged.Package.Id,ArchiveSha256=staged.Package.Sha256,Root=packageRelative,Files=ApfPackScanner.BuildFileState(data,Path.Combine(data,packageRelative.Replace('/',Path.DirectorySeparatorChar)))});
            }
            if(canceled())throw new OperationCanceledException();
            string payload=ApfJson.Serialize(receipt);
            byte[] key=ApfTransactionSecurity.LoadKey(Path.Combine(root,"GameData","LunaMultiplayer","Data","APFHelper.key"));
            Installer.AtomicText(requestPath+".prepared",ApfJson.Serialize(new PreparedEnvelope{Payload=payload,Mac=Mac(payload,key)}));
        }
        public static void Open(ApfSyncTransaction value,string requestPath)
        {
            string path=requestPath+".prepared";
            if(!File.Exists(path))return; // Authenticated historical transactions remain supported.
            string root=Path.GetFullPath(value.GameRoot);
            ApfPaths.EnsureNoReparsePoints(root,path);
            if(new FileInfo(path).Length>32L*1024*1024)throw new InvalidDataException("Prepared receipt is too large.");
            var envelope=ApfJson.Deserialize<PreparedEnvelope>(File.ReadAllText(path));
            byte[] key=ApfTransactionSecurity.LoadKey(Path.Combine(root,"GameData","LunaMultiplayer","Data","APFHelper.key"));
            if(envelope==null||envelope.Payload==null||!SameMac(envelope.Mac,Mac(envelope.Payload,key)))throw new InvalidDataException("Prepared receipt authorization failed.");
            var receipt=ApfJson.Deserialize<PreparedReceipt>(envelope.Payload);
            if(receipt==null||receipt.Authorization!=value.Authorization||receipt.Packages==null||receipt.Packages.Count!=value.Packages.Count)throw new InvalidDataException("Prepared receipt does not match this transaction.");
            if(receipt.DataDirectory==null||!Regex.IsMatch(receipt.DataDirectory,"^APF/p/[0-9a-f]{12}/GameData$"))throw new InvalidDataException("Prepared directory is not an owned short staging path.");
            string data=Path.Combine(root,receipt.DataDirectory.Replace('/',Path.DirectorySeparatorChar));
            ApfPaths.EnsureNoReparsePoints(root,data);
            var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try {
                if(!string.IsNullOrEmpty(receipt.PreviousClientManifestJson)) {
                    if(receipt.PreviousClientManifestJson.Length>4*1024*1024)throw new InvalidDataException("Previous client inventory is too large.");
                    var previous=ApfClientUpdateManifest.FromJson(receipt.PreviousClientManifestJson);
                    if(!ApfClientUpdateValidator.Validate(previous).IsValid)throw new InvalidDataException("Previous client inventory is invalid.");
                    string publicKey=Path.Combine(root,"GameData","LunaMultiplayer","Data","APFClientUpdatePublicKey.xml");
                    ApfPaths.EnsureNoReparsePoints(root,publicKey);
                    using(var signing=ApfClientUpdateSecurity.LoadXmlPublicKey(File.ReadAllText(publicKey)))if(!ApfClientUpdateSecurity.Verify(previous,signing))throw new InvalidDataException("Previous client signature is invalid.");
                    previousClient=previous.Files.ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
                }
                foreach(var retained in receipt.RetainedPackages??new List<PreparedPackage>()) {
                    var package=value.Manifest.ManagedPackages.SingleOrDefault(p=>string.Equals(p.Id,retained.Id,StringComparison.OrdinalIgnoreCase));
                    var previous=value.ExistingState.Packages.SingleOrDefault(p=>string.Equals(p.Id,retained.Id,StringComparison.OrdinalIgnoreCase));
                    if(package==null || previous==null || !ids.Add(retained.Id) || value.Packages.Any(p=>string.Equals(p.Package.Id,retained.Id,StringComparison.OrdinalIgnoreCase)) ||
                        retained.ArchiveSha256!=package.Sha256 || previous.ArchiveSha256!=package.Sha256 || previous.Version!=package.Version ||
                        retained.Root!=ApfPaths.PackageRoot(package) || retained.Files==null || retained.Files.Count==0 || !RuntimeFiles.SameFiles(previous.Files,retained.Files))
                        throw new InvalidDataException("Retained package differs from its authorized inventory.");
                    var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var file in retained.Files) {
                        string name=ApfPaths.NormalizeGameDataRelative(file.Path);
                        if(!ApfPaths.IsSafeRelative(name) || !paths.Add(name) ||
                            !(name.Equals(retained.Root,StringComparison.OrdinalIgnoreCase) || name.StartsWith(retained.Root+"/",StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException("Retained file escapes its package.");
                    }
                }
                if(!string.IsNullOrEmpty(receipt.DuplicateClientSha256)) {
                    string duplicate=Path.Combine(root,"Resources","GameData","LunaMultiplayer");
                    ValidateTree(root,duplicate);
                    if(!string.Equals(ApfJson.Sha256File(Path.Combine(duplicate,"Plugins","LmpClient.dll")),receipt.DuplicateClientSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Approved duplicate multiplayer client changed; approve again.");
                    duplicateClient=duplicate;
                }
                string clientPath=requestPath+".client";
                ApfPaths.EnsureNoReparsePoints(root,clientPath);
                if(!string.IsNullOrEmpty(receipt.BundledClientSha256)) {
                    if(!File.Exists(clientPath)||new FileInfo(clientPath).Length>16L*1024*1024||!string.Equals(ApfJson.Sha256File(clientPath),receipt.BundledClientSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Bundled client request changed.");
                    var client=ApfJson.Deserialize<ApfClientUpdateTransaction>(File.ReadAllText(clientPath));
                    if(client==null||!ApfTransactionSecurity.Verify(client,key)||!string.Equals(Path.GetFullPath(client.GameRoot),root,StringComparison.OrdinalIgnoreCase)||!string.Equals(Path.GetFullPath(client.GameDataPath),Path.Combine(root,"GameData"),StringComparison.OrdinalIgnoreCase)||client.ProcessId!=value.ProcessId||client.Manifest.Version!=value.Manifest.RequiredClientVersion||client.Approval==null)throw new InvalidDataException("Bundled client authorization differs from the pack.");
                    string publicKey=Path.Combine(root,"GameData","LunaMultiplayer","Data","APFClientUpdatePublicKey.xml");
                    ApfPaths.EnsureNoReparsePoints(root,publicKey);
                    using(var signing=ApfClientUpdateSecurity.LoadXmlPublicKey(File.ReadAllText(publicKey)))if(!ApfClientUpdateSecurity.Verify(client.Manifest,signing))throw new InvalidDataException("Bundled client signature is invalid.");
                    if(!ApfPaths.IsUnder(client.ArchivePath,Path.Combine(root,"APF",".client-update-staging")))throw new InvalidDataException("Bundled client archive escapes staging.");
                    ApfPaths.EnsureNoReparsePoints(root,client.ArchivePath);
                    locks.Add(new FileStream(client.ArchivePath,FileMode.Open,FileAccess.Read,FileShare.Read));
                    ApfArchiveInstaller.ValidateClientUpdateArchive(client.ArchivePath,client.Manifest,root);
                    client.Approval.EnsureCurrent(root);
                    bundledClient=client;
                }else if(File.Exists(clientPath))throw new InvalidDataException("Unsigned bundled client request.");
                foreach(var prepared in receipt.Packages) {
                    var package=value.Packages.SingleOrDefault(p=>p.Package.Id==prepared.Id)?.Package;
                    if(package==null||!ids.Add(prepared.Id)||prepared.ArchiveSha256!=package.Sha256||prepared.Root!=ApfPaths.PackageRoot(package)||prepared.Files==null)throw new InvalidDataException("Prepared package identity differs.");
                    string packageRoot=Path.Combine(data,prepared.Root.Replace('/',Path.DirectorySeparatorChar));
                    ApfPaths.EnsureNoReparsePoints(root,packageRoot);
                    var expected=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var file in prepared.Files) {
                        string relative=ApfPaths.NormalizeGameDataRelative(file.Path);
                        if(!ApfPaths.IsSafeRelative(relative)||!expected.Add(relative))throw new InvalidDataException("Unsafe or duplicate prepared file.");
                        string target=Path.GetFullPath(Path.Combine(data,relative.Replace('/',Path.DirectorySeparatorChar)));
                        if(!string.Equals(target,packageRoot,StringComparison.OrdinalIgnoreCase)&&!ApfPaths.IsUnder(target,packageRoot))throw new InvalidDataException("Prepared file escapes its package.");
                        PlainFile(root,target);
                        var input=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read);
                        locks.Add(input);
                        fileLocks.Add(relative,input);
                        using(var hash=SHA256.Create())if(!string.Equals(ApfJson.ToHex(hash.ComputeHash(input)),file.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Prepared file changed: "+file.Path);
                    }
                    string[] actual=File.Exists(packageRoot)?new[]{packageRoot}:Directory.GetFiles(packageRoot,"*",SearchOption.AllDirectories);
                    foreach(string file in actual){PlainFile(root,file);if(!expected.Contains(file.Substring(data.Length+1).Replace('\\','/')))throw new InvalidDataException("Unexpected prepared file.");}
                    if(actual.Length!=expected.Count)throw new InvalidDataException("Prepared file count differs.");
                }
                active=receipt;transaction=value;preparedData=data;
            }catch{Close();throw;}
        }
        public static bool ArchiveReady(string archive,ApfPackage package,string gameData)
        {
            return active!=null&&transaction.Packages.Any(p=>p.Package.Id==package.Id&&p.Package.Sha256==package.Sha256&&string.Equals(Path.GetFullPath(p.ArchivePath),Path.GetFullPath(archive),StringComparison.OrdinalIgnoreCase))&&string.Equals(Path.GetFullPath(gameData),Path.GetFullPath(transaction.GameDataPath),StringComparison.OrdinalIgnoreCase);
        }
        public static void RefreshUserSettings(ApfSyncTransaction current)
        {
            if(active==null || transaction==null) {
                if(current.Packages.Any(p=>UserSettings.Paths.Any(s=>s.StartsWith(ApfPaths.PackageRoot(p.Package)+"/",StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(current.GameRoot,"GameData",s.Replace('/',Path.DirectorySeparatorChar))))))
                    throw new InvalidDataException("Prepare this update again before replacing packages with saved settings.");
                return;
            }
            if(current.Authorization!=transaction.Authorization)throw new InvalidDataException("Settings preservation differs from the authorized transaction.");
            // Run only after KSP has exited and its executable is locked. Mods
            // may save their final preferences after in-game preparation.
            ReleaseDirectories();
            foreach(var prepared in active.Packages) {
                var package=transaction.Packages.Single(p=>p.Package.Id==prepared.Id).Package;
                var settings=UserSettings.Paths.Where(p=>p.StartsWith(prepared.Root+"/",StringComparison.OrdinalIgnoreCase)).ToArray();
                if(settings.Length==0)continue;
                foreach(var file in prepared.Files.Where(f=>UserSettings.IsSetting(f.Path)).ToArray()) {
                    string key=ApfPaths.NormalizeGameDataRelative(file.Path);
                    fileLocks[key].Dispose();fileLocks.Remove(key);
                }
                UserSettings.PreserveExisting(transaction.GameRoot,preparedData,package);
                prepared.Files.RemoveAll(f=>UserSettings.IsSetting(f.Path));
                foreach(string relative in settings) {
                    string target=Path.Combine(preparedData,relative.Replace('/',Path.DirectorySeparatorChar));
                    ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,target);
                    if(!File.Exists(target))continue;
                    PlainFile(transaction.GameRoot,target);
                    var input=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read);
                    locks.Add(input);fileLocks.Add(ApfPaths.NormalizeGameDataRelative(relative),input);
                    string hash;using(var algorithm=SHA256.Create())hash=ApfJson.ToHex(algorithm.ComputeHash(input));
                    prepared.Files.Add(new ApfFileState{Path="GameData/"+relative,Sha256=hash});
                }
            }
            ReleaseDirectories();
        }
        public static void PreserveLocalMods(ApfSyncTransaction current)
        {
            if(active==null || current.Authorization!=transaction.Authorization ||
                !LocalModOwner.Matches(current.GameRoot,current.Manifest))return;
            foreach(var package in active.Packages) {
                var previous=(current.ExistingState.Packages??new List<ApfPackageState>()).FirstOrDefault(
                    p=>string.Equals(ApfPaths.NormalizeGameDataRelative(p.Root),package.Root,StringComparison.OrdinalIgnoreCase));
                string original=Path.Combine(current.GameDataPath,package.Root.Replace('/',Path.DirectorySeparatorChar));
                var stock=package.Files.ToArray();
                var inventory=stock.ToDictionary(f=>ApfPaths.NormalizeGameDataRelative(f.Path),StringComparer.OrdinalIgnoreCase);
                foreach(var item in LocalModOwner.Overlay(current.GameRoot,current.GameDataPath,original,preparedData,previous?.Files,stock)) {
                    if(!unmodifiedFiles.ContainsKey(package.Id))unmodifiedFiles.Add(package.Id,stock.ToList());
                    string target=Path.Combine(preparedData,item.Key.Replace('/',Path.DirectorySeparatorChar));
                    ApfPaths.EnsureNoReparsePoints(current.GameRoot,item.Value);
                    ApfPaths.EnsureNoReparsePoints(current.GameRoot,target);
                    if(inventory.TryGetValue(item.Key,out var prior)) {
                        fileLocks[item.Key].Dispose();fileLocks.Remove(item.Key);
                        package.Files.Remove(prior);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using(var input=new FileStream(item.Value,FileMode.Open,FileAccess.Read,FileShare.Read))
                    using(var output=new FileStream(target,FileMode.Create,FileAccess.Write,FileShare.None))
                        input.CopyTo(output);
                    PlainFile(current.GameRoot,target);
                    var held=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read);
                    locks.Add(held);fileLocks.Add(item.Key,held);
                    using(var hash=SHA256.Create())package.Files.Add(new ApfFileState{Path="GameData/"+item.Key,Sha256=ApfJson.ToHex(hash.ComputeHash(held))});
                }
                ReleaseDirectories();
            }
        }
        public static void VerifyOwnerRemovals(string gameData,ApfSyncPlan plan)
        {
            if(active==null || !string.Equals(Path.GetFullPath(gameData),Path.GetFullPath(transaction.GameDataPath),StringComparison.OrdinalIgnoreCase) ||
                !LocalModOwner.Matches(transaction.GameRoot,transaction.Manifest))return;
            // The owner can keep untracked content, not a file scheduled for removal.
            plan.Delete.Clear();
            foreach(var change in transaction.Deletes) {
                string target=Path.Combine(gameData,ApfPaths.NormalizeGameDataRelative(change.RelativePath).Replace('/',Path.DirectorySeparatorChar));
                if(File.Exists(target)||Directory.Exists(target))plan.Delete.Add(change);
            }
        }
        public static void CommitClient()
        {
            if(bundledClient==null)return;
            // The enclosing pack runner has consumed its authorization, holds
            // the installer lock, and has already waited for the original KSP.
            var client=bundledClient;bundledClient=null;
            client.ProcessId=0;
            ApfArchiveInstaller.ApplyClientUpdate(client);
        }
        public static void DisableDuplicate()
        {
            if(duplicateClient==null)return;
            string root=Path.GetFullPath(transaction.GameRoot);
            ValidateTree(root,duplicateClient);
            if(!string.Equals(ApfJson.Sha256File(Path.Combine(duplicateClient,"Plugins","LmpClient.dll")),active.DuplicateClientSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Duplicate multiplayer client changed during preparation.");
            string destination=Path.Combine(root,"APF",".disabled-install-copies",Guid.NewGuid().ToString("N"),"LunaMultiplayer");
            ApfPaths.EnsureNoReparsePoints(root,destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            Directory.Move(duplicateClient,destination);
            duplicateClient=null;
        }
        private static void ValidateTree(string root,string directory)
        {
            ApfPaths.EnsureNoReparsePoints(root,directory);
            foreach(string entry in Directory.GetFileSystemEntries(directory)) {
                ApfPaths.EnsureNoReparsePoints(root,entry);
                if(Directory.Exists(entry))ValidateTree(root,entry);
            }
        }
        public static List<string> Extract(string archive,ApfPackage package,string gameData)
        {
            if(!ArchiveReady(archive,package,gameData))return null;
            string relative=ApfPaths.PackageRoot(package);
            string source=Path.Combine(preparedData,relative.Replace('/',Path.DirectorySeparatorChar));
            // PackageRoot is a case-folded comparison key. KSP model URLs are
            // case-sensitive even on Windows; never use that key as the name
            // of the directory being installed.
            string canonical=PackageCasing.CanonicalRoot(package);
            if(!string.Equals(ApfPaths.Normalize(canonical),relative,StringComparison.Ordinal))
                throw new InvalidDataException("Canonical package path differs from its validated identity.");
            string target=Path.Combine(gameData,canonical.Replace('/',Path.DirectorySeparatorChar));
            ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,source);ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,target);
            if(Directory.Exists(target)||File.Exists(target))throw new IOException("Prepared package target was not vacated.");
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var prepared=active.Packages.Single(p=>p.Id==package.Id);
            // Windows refuses parent-directory rename while children are open.
            // Reopen and hash after the rename, then retain locks until commit.
            foreach(var file in prepared.Files){string key=ApfPaths.NormalizeGameDataRelative(file.Path);fileLocks[key].Dispose();fileLocks.Remove(key);}
            ReleaseDirectories();
            // Ordinary path-based mutation needs directory sharing released.
            // Revalidate both complete paths immediately before that mutation;
            // the cache is empty and cannot authorize a stale directory here.
            ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,source);
            ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,target);
            if(Directory.Exists(source))AtomicFiles.MoveDirectory(transaction.GameRoot,source,target);else File.Move(source,target);
            foreach(var file in prepared.Files) {
                string relativeFile=ApfPaths.NormalizeGameDataRelative(file.Path);
                string destination=Path.Combine(gameData,relativeFile.Replace('/',Path.DirectorySeparatorChar));
                PlainFile(transaction.GameRoot,destination);
                var input=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read);locks.Add(input);fileLocks.Add(relativeFile,input);
                using(var hash=SHA256.Create())if(!string.Equals(ApfJson.ToHex(hash.ComputeHash(input)),file.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Committed prepared bytes differ: "+file.Path);
            }
            return prepared.Files.Select(f=>Path.Combine(gameData,ApfPaths.NormalizeGameDataRelative(f.Path).Replace('/',Path.DirectorySeparatorChar))).ToList();
        }
        public static List<ApfFileState> Files(string gameData,string packagePath)
        {
            if(active==null||!string.Equals(Path.GetFullPath(gameData),Path.GetFullPath(transaction.GameDataPath),StringComparison.OrdinalIgnoreCase))return null;
            var package=active.Packages.SingleOrDefault(p=>string.Equals(Path.GetFullPath(packagePath),Path.GetFullPath(Path.Combine(gameData,p.Root.Replace('/',Path.DirectorySeparatorChar))),StringComparison.OrdinalIgnoreCase));
            if(package==null) {
                var retained=(active.RetainedPackages??new List<PreparedPackage>()).SingleOrDefault(p=>string.Equals(Path.GetFullPath(packagePath),Path.GetFullPath(Path.Combine(gameData,p.Root.Replace('/',Path.DirectorySeparatorChar))),StringComparison.OrdinalIgnoreCase));
                if(retained==null)return null;
                ApfPaths.EnsureNoReparsePoints(transaction.GameRoot,packagePath);
                if(!Directory.Exists(packagePath)&&!File.Exists(packagePath))throw new InvalidDataException("Retained package root is missing; run Verify / repair.");
                return retained.Files;
            }
            // Reject removals/additions even while immutable file handles prevent writes.
            string[] actual=File.Exists(packagePath)?new[]{packagePath}:Directory.GetFiles(packagePath,"*",SearchOption.AllDirectories);
            var paths=new HashSet<string>(package.Files.Select(f=>ApfPaths.NormalizeGameDataRelative(f.Path)),StringComparer.OrdinalIgnoreCase);
            if(actual.Length!=paths.Count||actual.Any(f=>!paths.Contains(f.Substring(gameData.Length+1).Replace('\\','/'))))throw new InvalidDataException("Prepared installed package paths changed.");
            foreach(string file in actual) {
                PlainFile(transaction.GameRoot,file);
                // The installed path must still name the exact locked file.
                using(var current=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)) {
                    if(!GetFileInformationByHandle(fileLocks[file.Substring(gameData.Length+1).Replace('\\','/')].SafeFileHandle.DangerousGetHandle(),out var held)||!GetFileInformationByHandle(current.SafeFileHandle.DangerousGetHandle(),out var now)||held.Volume!=now.Volume||held.IndexHigh!=now.IndexHigh||held.IndexLow!=now.IndexLow)throw new InvalidDataException("Prepared installed file identity changed.");
                }
            }
            // Store the upstream inventory, after checking the actual installed overlay.
            return unmodifiedFiles.TryGetValue(package.Id,out var stock)?stock:package.Files;
        }
        public static bool ClientUnchanged(string root,ApfClientUpdateFile file)
        {
            return active!=null && transaction!=null && previousClient!=null && string.Equals(Path.GetFullPath(root),Path.GetFullPath(transaction.GameRoot),StringComparison.OrdinalIgnoreCase) &&
                previousClient.TryGetValue(file.Path,out var previous) && previous.SizeBytes==file.SizeBytes && string.Equals(previous.Sha256,file.Sha256,StringComparison.OrdinalIgnoreCase);
        }
        public static void Close(){active=null;transaction=null;preparedData=null;bundledClient=null;duplicateClient=null;previousClient=null;unmodifiedFiles.Clear();foreach(var input in locks)input.Dispose();locks.Clear();fileLocks.Clear();ReleaseDirectories();}
        public static void ReleaseDirectories(){foreach(var handle in directoryLocks.Values)handle.Dispose();directoryLocks.Clear();}
        private static void PlainFile(string root,string path)
        {
            root=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            path=Path.GetFullPath(path);
            if(!ApfPaths.IsUnder(path,root))throw new InvalidDataException("Prepared file escapes its game root.");
            PlainDirectory(root,Path.GetDirectoryName(path));
            var attributes=File.GetAttributes(path);
            if((attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)throw new InvalidDataException("Prepared file is not a plain regular file.");
        }
        internal static void PlainDirectory(string root,string path)
        {
            root=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);path=Path.GetFullPath(path);
            if(directoryLocks.TryGetValue(path,out var existing)) {
                // Attribute-only opens can retag some directories despite data
                // sharing restrictions. Recheck every held ancestor HANDLE,
                // without repeating expensive path-resolution walks per file.
                if(!GetFileInformationByHandle(existing.DangerousGetHandle(),out var current)||(current.Attributes&0x10)==0||(current.Attributes&0x400)!=0)throw new InvalidDataException("Secured directory attributes changed.");
                if(!string.Equals(path,root,StringComparison.OrdinalIgnoreCase))PlainDirectory(root,Path.GetDirectoryName(path));
                return;
            }
            if(string.Equals(path,root,StringComparison.OrdinalIgnoreCase))ApfPaths.EnsureNoReparsePoints(root,root);
            else {
                if(!ApfPaths.IsUnder(path,root))throw new InvalidDataException("Prepared directory escapes its game root.");
                PlainDirectory(root,Path.GetDirectoryName(path));
            }
            // A non-delete-sharing directory handle prevents rename/reparse
            // replacement, so verified ancestors can safely be reused. Open the
            // reparse point itself and inspect the HANDLE, closing the check/open
            // race. Do not merely cache a prior path-based attributes result.
            // FILE_LIST_DIRECTORY participates in Windows sharing checks;
            // desiredAccess=0 metadata handles do not prevent rename.
            var handle=CreateFile(path,1,1,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            if(handle.IsInvalid){handle.Dispose();throw new IOException("Could not secure prepared directory: "+path);}
            if(!GetFileInformationByHandle(handle.DangerousGetHandle(),out var information)||(information.Attributes&0x10)==0||(information.Attributes&0x400)!=0){handle.Dispose();throw new InvalidDataException("Prepared directory is not a plain directory.");}
            directoryLocks.Add(path,handle);
        }
        [StructLayout(LayoutKind.Sequential)]private struct FileIdentity { public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow; }
        internal static void SettingsDirectory(string root,string path)
        {
            if(!Directory.Exists(path)) {
                SettingsDirectory(root,Path.GetDirectoryName(path));
                Directory.CreateDirectory(path);
            }
            PlainDirectory(root,path);
        }
        internal static FileStream SettingsFile(string root,string path,FileMode mode,FileAccess access)
        {
            PlainDirectory(root,Path.GetDirectoryName(path));
            var input=new FileStream(path,mode,access,FileShare.Read);
            try {
                if(!GetFileInformationByHandle(input.SafeFileHandle.DangerousGetHandle(),out var information) ||
                   (information.Attributes&0x410)!=0 || information.Links!=1)
                    throw new InvalidDataException("Settings must be plain, unlinked files.");
                var final=new StringBuilder(32768);
                uint length=GetFinalPathNameByHandle(input.SafeFileHandle.DangerousGetHandle(),final,(uint)final.Capacity,0);
                string resolved=final.ToString();
                if(resolved.StartsWith("\\\\?\\",StringComparison.Ordinal))resolved=resolved.Substring(4);
                if(length==0 || length>=final.Capacity || !string.Equals(Path.GetFullPath(resolved),Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Settings file resolves outside its authorized path.");
                return input;
            }catch{input.Dispose();throw;}
        }
        [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,SetLastError=true)]private static extern uint GetFinalPathNameByHandle(IntPtr handle,StringBuilder path,uint length,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetFileInformationByHandle(IntPtr handle,out FileIdentity information);
        [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]private static extern SafeFileHandle CreateFile(string path,uint access,uint sharing,IntPtr security,uint disposition,uint flags,IntPtr template);
        private static string Mac(string payload,byte[] key){using(var hash=new HMACSHA256(key))return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(payload)));}
        private static bool SameMac(string left,string right){if(left==null||left.Length!=right.Length)return false;int difference=0;for(int i=0;i<left.Length;i++)difference|=left[i]^right[i];return difference==0;}
    }
}
