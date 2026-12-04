using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ApfCore;

namespace KesasInstall
{
    internal static class LocalModOwner
    {
        private const string OwnerFingerprint="243d9b1c0f82dba22465eb314c6930853a9b6677492f78c02fdee587cf2dd167";
        private static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;

        internal static bool Matches(string root,ApfPackManifest manifest)
        {
            return manifest.ServerId=="kesas-b6286df413b9426f" && manifest.PackId=="kesas" &&
                MatchesKey(root,OwnerFingerprint);
        }

        internal static bool MatchesKey(string root,string fingerprint)
        {
            try {
                string path=Path.Combine(root,"APF","Identity","private-key.xml");
                ApfPaths.EnsureNoReparsePoints(root,path);
                using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                using(var reader=new StreamReader(stream))
                using(var rsa=new RSACryptoServiceProvider())
                using(var sha=SHA256.Create()) {
                    if(stream.Length>16384)return false;
                    rsa.PersistKeyInCsp=false;
                    rsa.FromXmlString(reader.ReadToEnd());
                    if(rsa.PublicOnly)return false;
                    var key=rsa.ExportParameters(false);
                    string publicKey=Convert.ToBase64String(key.Modulus)+"."+Convert.ToBase64String(key.Exponent);
                    string accountId="key-"+ApfJson.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(publicKey)));
                    return string.Equals(fingerprint,ApfJson.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(accountId))),StringComparison.Ordinal);
                }
            } catch(Exception error) when(error is IOException || error is UnauthorizedAccessException ||
                error is CryptographicException || error is FormatException || error is ArgumentException ||
                error is System.Xml.XmlException) {return false;}
        }

        internal static IEnumerable<ApfDeleteChange> RemovedFiles(string root,ApfPackManifest manifest,IEnumerable<ApfPackageState> previous)
        {
            string data=Path.Combine(root,"GameData");
            var active=manifest.ManagedPackages.Select(ApfPaths.PackageRoot).Concat(
                (manifest.ProtectedRoots??new List<string>()).Select(ApfPaths.NormalizeGameDataRelative)).
                Concat(manifest.ClientOnly.SelectMany(rule=>rule.PathRoots).Select(ApfPaths.NormalizeGameDataRelative)).ToArray();
            var emitted=new HashSet<string>(Paths);
            foreach(var package in previous) {
                string owner=ApfPaths.NormalizeGameDataRelative(package.Root);
                if(string.IsNullOrEmpty(owner)||active.Any(r=>Within(r,owner)||Within(owner,r)))continue;
                foreach(var file in package.Files??new List<ApfFileState>()) {
                    string key=ApfPaths.NormalizeGameDataRelative(file.Path);
                    if(!ApfPaths.IsSafeRelative(key)||!Within(key,owner)||ApfPaths.IsBuiltInProtectedTopLevel(key.Split('/')[0])||
                       !emitted.Add(key))continue;
                    string target=Path.Combine(data,key.Replace('/',Path.DirectorySeparatorChar));
                    ApfPaths.EnsureNoReparsePoints(root,target);
                    if(File.Exists(target))yield return new ApfDeleteChange {RelativePath="GameData/"+key,Reason="Removed from the selected profile"};
                }
            }
        }

        internal static IEnumerable<KeyValuePair<string,string>> Overlay(string root,string data,string source,string stage,
            IEnumerable<ApfFileState> previous,IEnumerable<ApfFileState> incoming)
        {
            data=Path.GetFullPath(data);
            source=Path.GetFullPath(source);
            stage=Path.GetFullPath(stage);
            if(!ApfPaths.IsUnder(source,data)||Paths.Equals(source,data))throw new InvalidDataException("Local mod root escapes GameData.");
            var before=Inventory(previous);
            var next=Inventory(incoming);
            foreach(string file in PlainFiles(root,source)) {
                string relative=file.Substring(data.Length+1).Replace('\\','/');
                if(!ApfPaths.IsSafeRelative(relative))throw new InvalidDataException("Unsafe local mod path.");
                string target=Path.Combine(stage,relative.Replace('/',Path.DirectorySeparatorChar));
                if(before.TryGetValue(relative,out var oldHash)) {
                    if(!next.TryGetValue(relative,out var newHash) || !Paths.Equals(oldHash,newHash) ||
                        Paths.Equals(newHash,ApfJson.Sha256File(file)))continue;
                } else if(next.ContainsKey(relative))continue;
                if(Directory.Exists(target))continue;
                bool blocked=false;
                for(string parent=Path.GetDirectoryName(target); parent!=null&&!Paths.Equals(parent,stage);parent=Path.GetDirectoryName(parent))
                    if(File.Exists(parent)){blocked=true;break;}
                if(!blocked)yield return new KeyValuePair<string,string>(relative,file);
            }
        }

        private static Dictionary<string,string> Inventory(IEnumerable<ApfFileState> files) =>
            (files??Enumerable.Empty<ApfFileState>()).ToDictionary(f=>ApfPaths.NormalizeGameDataRelative(f.Path),f=>f.Sha256,Paths);

        private static bool Within(string path,string prefix) =>
            Paths.Equals(path,prefix)||path.StartsWith(prefix+"/",StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<string> PlainFiles(string root,string path)
        {
            ApfPaths.EnsureNoReparsePoints(root,path);
            if(Directory.Exists(path)) {
                foreach(string entry in Directory.EnumerateFileSystemEntries(path))
                    foreach(string file in PlainFiles(root,entry))yield return file;
            } else if(File.Exists(path))yield return path;
        }
    }
}
