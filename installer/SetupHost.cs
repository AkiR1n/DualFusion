// Compiled as a windowless .NET Framework executable by Build.ps1. Runs from
// NSIS's private plugin directory, never from the directory being replaced.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32;
using System.Windows.Automation;

internal static class SetupHost {
    static readonly string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string DefaultApp=Path.Combine(Local,@"Programs\DualFusion\DualFusion.exe");
    static readonly string Folder=Path.Combine(Local,"DualFusion");
    static readonly string Temp=AppDomain.CurrentDomain.BaseDirectory;
    static readonly string[] Names={"ViGEmBus","HidHide"};
    static readonly string[] Digests={
        "89220A7865076B342892F98865F3499FB7C4CFD673159E89D352C360FD014C6A",
        "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6"
    };
    static readonly string[] OwnedUninstallValues={
        "DisplayName","DisplayVersion","Publisher","InstallLocation",
        "DisplayIcon","UninstallString","NoModify","NoRepair","EstimatedSize"
    };
    const string UninstallSubKey=@"Software\Microsoft\Windows\CurrentVersion\Uninstall\DualFusion";
    const int HrFileNotFound=unchecked((int)0x80070002);
    const int HrPathNotFound=unchecked((int)0x80070003);
    const int HrAccessDenied=unchecked((int)0x80070005);
    const int TaskCreateOrUpdate=6;
    const int TaskLogonInteractiveToken=3;
    const uint FileAttributeDirectory=0x10;
    const uint FileAttributeReparsePoint=0x400;
    const uint InvalidFileAttributes=0xFFFFFFFF;
    const uint FileFlagBackupSemantics=0x02000000;
    const uint FileShareAll=7;
    const uint OpenExisting=3;
    const uint VolumeNameGuid=0x1;
    static readonly IntPtr InvalidHandleValue=new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct FILETIME { public uint Low; public uint High; }

    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetDriveTypeW(string rootPathName);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr CreateFileW(string path,uint access,uint share,IntPtr sec,uint disp,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(IntPtr handle,StringBuilder path,uint cch,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(IntPtr handle,out BY_HANDLE_FILE_INFORMATION info);

    static void Log(string message){
        try{
            Directory.CreateDirectory(Folder);
            string path=Path.Combine(Folder,"setup.log");
            if(File.Exists(path) && new FileInfo(path).Length>=512000){
                if(File.Exists(path+".old"))File.Replace(path,path+".old",null);
                else File.Move(path,path+".old");
            }
            File.AppendAllText(path,DateTimeOffset.Now.ToString("O")+"  "+message+Environment.NewLine);
        }catch{}
    }
    static bool IsAsciiLetter(char c){
        return (c>='A' && c<='Z') || (c>='a' && c<='z');
    }
    static string NormalizePath(string raw){
        if(string.IsNullOrWhiteSpace(raw))return null;
        string trimmed=raw.Trim().Trim('"').Trim();
        if(trimmed.Length<3 || !IsAsciiLetter(trimmed[0]) || trimmed[1]!=':' || (trimmed[2]!='\\' && trimmed[2]!='/'))return null;
        try{
            string full=Path.GetFullPath(trimmed);
            string root=Path.GetPathRoot(full)??"";
            if(!string.Equals(full,root,StringComparison.OrdinalIgnoreCase))
                full=full.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            return full;
        }catch{return null;}
    }
    static bool IsAvailableLocalInstallDir(string norm){
        if(string.IsNullOrEmpty(norm) || norm.Length<=3)return false;
        string root=Path.GetPathRoot(norm)??"";
        if(string.Equals(norm,root,StringComparison.OrdinalIgnoreCase))return false;
        uint dt=GetDriveTypeW(norm.Substring(0,2)+"\\");
        return dt!=0 && dt!=1 && dt!=5;
    }
    static string AppExeFromDir(string dir){
        string norm=NormalizePath(dir);
        if(norm==null)return null;
        try{return Path.GetFullPath(Path.Combine(norm,"DualFusion.exe"));}
        catch{return null;}
    }
    static string[] CollectAppPaths(string[] args,int startIndex){
        var list=new List<string>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=startIndex;i<args.Length;i++){
            string exe=AppExeFromDir(args[i]);
            if(exe!=null && seen.Add(exe))list.Add(exe);
        }
        if(list.Count==0)list.Add(DefaultApp);
        return list.ToArray();
    }
    static bool MatchesAny(string candidate,string[] targets){
        string norm=NormalizePath(candidate);
        if(norm==null)return false;
        foreach(var t in targets){
            if(string.Equals(norm,t,StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    static bool HasNamedValue(RegistryKey key,string name){
        foreach(string existing in key.GetValueNames()){
            if(string.Equals(existing,name,StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    // 3-state registry query aligned with CoreRuntime.ReadRegisteredInstallLocation:
    // Checks value-name enumeration independently of GetValue decoding so unsupported native types (e.g. REG_NONE)
    // fail closed (80) instead of masquerading as absent (0).
    // Writes UTF-16LE (no BOM) for NSIS FileReadUTF16LE so non-ASCII/CJK paths round-trip losslessly.
    // Returns 0=confirmed absent, 10=present & valid, 80=empty/wrong-type/invalid/unavailable/unreadable.
    static int ReadRegisteredInstallLocation(string outFile){
        try{
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.OpenSubKey(UninstallSubKey,writable:false)){
                if(key==null)return 0;
                if(!HasNamedValue(key,"InstallLocation"))return 0;
                var kind=key.GetValueKind("InstallLocation");
                if(kind!=RegistryValueKind.String && kind!=RegistryValueKind.ExpandString)return 80;
                object raw=key.GetValue("InstallLocation",null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                string s=raw as string;
                if(string.IsNullOrWhiteSpace(s))return 80;
                string norm=NormalizePath(s);
                if(!IsAvailableLocalInstallDir(norm))return 80;
                if(!string.IsNullOrWhiteSpace(outFile))
                    File.WriteAllText(outFile,norm,new UnicodeEncoding(false,false));
                return 10;
            }
        }catch(Exception ex){
            Log("ReadRegisteredInstallLocation failed: "+ex.GetType().Name+" "+ex.Message);
            return 80;
        }
    }
    interface IUninstallRegStore {
        bool KeyExists();
        bool TryGetValue(string name,out object value,out RegistryValueKind kind);
        void EnsureKey();
        void SetValue(string name,object value,RegistryValueKind kind);
        void DeleteValueIfPresent(string name);
        void DeleteKeyIfEmpty();
    }
    sealed class Win32UninstallRegStore : IUninstallRegStore {
        public bool KeyExists(){
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.OpenSubKey(UninstallSubKey,writable:false))
                return key!=null;
        }
        public bool TryGetValue(string name,out object value,out RegistryValueKind kind){
            value=null;
            kind=RegistryValueKind.Unknown;
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.OpenSubKey(UninstallSubKey,writable:false)){
                if(key==null)return false;
                // Establish presence via value-name enumeration independently of GetValue decoding so
                // unsupported native registry types (where .NET GetValue returns null) are NEVER misclassified as absent.
                if(!HasNamedValue(key,name))return false;
                kind=key.GetValueKind(name);
                value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                return true;
            }
        }
        public void EnsureKey(){
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.CreateSubKey(UninstallSubKey)){
                if(key==null)throw new IOException("CreateSubKey returned null");
            }
        }
        public void SetValue(string name,object value,RegistryValueKind kind){
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.CreateSubKey(UninstallSubKey)){
                if(key==null)throw new IOException("CreateSubKey returned null");
                key.SetValue(name,value,kind);
            }
        }
        public void DeleteValueIfPresent(string name){
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
            using(var key=baseKey.OpenSubKey(UninstallSubKey,writable:true)){
                if(key!=null)key.DeleteValue(name,throwOnMissingValue:false);
            }
        }
        public void DeleteKeyIfEmpty(){
            using(var baseKey=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64)){
                bool empty=false;
                using(var key=baseKey.OpenSubKey(UninstallSubKey,writable:false)){
                    if(key==null)return;
                    empty=(key.SubKeyCount==0 && key.ValueCount==0);
                }
                if(empty)baseKey.DeleteSubKey(UninstallSubKey,throwOnMissingSubKey:false);
            }
        }
    }
    sealed class ParsedRegRestoreItem {
        public string Name;
        public bool Present;
        public RegistryValueKind Kind;
        public object Value;
    }
    static bool IsOwnedUninstallValue(string name){
        foreach(string owned in OwnedUninstallValues){
            if(string.Equals(owned,name,StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    // Non-destructive Uninstall registry snapshot & restoration scoped strictly to the 9 installer-owned values.
    // Preserves key existence, per-value presence, exact RegistryValueKind, unrelated values, and child subkeys.
    static int BackupUninstallRegistryCore(IUninstallRegStore store,string outFile){
        if(string.IsNullOrWhiteSpace(outFile))return 87;
        try{
            var doc=new XmlDocument{XmlResolver=null};
            var root=doc.CreateElement("DualFusionRegBackup");
            if(!store.KeyExists()){
                root.SetAttribute("existed","0");
            }else{
                root.SetAttribute("existed","1");
                foreach(string name in OwnedUninstallValues){
                    object val;
                    RegistryValueKind kind;
                    var entry=doc.CreateElement("Value");
                    entry.SetAttribute("name",name);
                    if(!store.TryGetValue(name,out val,out kind)){
                        entry.SetAttribute("present","0");
                        root.AppendChild(entry);
                        continue;
                    }
                    if(val==null){
                        Log("BackupUninstallRegistry undecodable existing value for "+name+": kind="+kind);
                        return 32;
                    }
                    entry.SetAttribute("present","1");
                    entry.SetAttribute("kind",kind.ToString());
                    switch(kind){
                        case RegistryValueKind.String:
                        case RegistryValueKind.ExpandString:
                            if(!(val is string))return 32;
                            entry.InnerText=(string)val;
                            break;
                        case RegistryValueKind.DWord:
                            entry.InnerText=unchecked((int)val).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            break;
                        case RegistryValueKind.QWord:
                            entry.InnerText=unchecked((long)val).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            break;
                        case RegistryValueKind.Binary:
                            if(!(val is byte[]))return 32;
                            entry.InnerText=Convert.ToBase64String((byte[])val);
                            break;
                        case RegistryValueKind.MultiString:
                            if(!(val is string[]))return 32;
                            foreach(string line in (string[])val){
                                var item=doc.CreateElement("Line");
                                item.InnerText=line??"";
                                entry.AppendChild(item);
                            }
                            break;
                        default:
                            Log("BackupUninstallRegistry unsupported value kind for "+name+": "+kind);
                            return 32;
                    }
                    root.AppendChild(entry);
                }
            }
            doc.AppendChild(root);
            File.WriteAllText(outFile,doc.OuterXml,new UTF8Encoding(false));
            return 0;
        }catch(Exception ex){
            Log("BackupUninstallRegistry failed: "+ex.Message);
            return 32;
        }
    }
    static int RestoreUninstallRegistryCore(IUninstallRegStore store,string backupFile){
        if(string.IsNullOrWhiteSpace(backupFile) || !File.Exists(backupFile))return 32;
        try{
            var doc=new XmlDocument{XmlResolver=null};
            doc.LoadXml(File.ReadAllText(backupFile,Encoding.UTF8));
            var root=doc.DocumentElement;
            if(root==null || root.Name!="DualFusionRegBackup")return 32;
            string existedAttr=root.GetAttribute("existed");
            if(existedAttr!="0" && existedAttr!="1")return 32;
            bool existed=(existedAttr=="1");

            // Strictly validate ALL snapshot entries BEFORE performing any registry mutation.
            var parsed=new List<ParsedRegRestoreItem>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(XmlNode node in root.ChildNodes){
                if(node is XmlWhitespace || node is XmlComment)continue;
                var entry=node as XmlElement;
                if(entry==null || entry.Name!="Value")return 32;
                if(!existed)return 32;
                string name=entry.GetAttribute("name");
                if(string.IsNullOrEmpty(name) || !IsOwnedUninstallValue(name) || !seen.Add(name))return 32;
                string presentAttr=entry.GetAttribute("present");
                if(presentAttr!="0" && presentAttr!="1")return 32;
                if(presentAttr=="0"){
                    parsed.Add(new ParsedRegRestoreItem{Name=name,Present=false});
                    continue;
                }
                RegistryValueKind kind;
                if(!Enum.TryParse(entry.GetAttribute("kind"),out kind))return 32;
                object typedVal;
                switch(kind){
                    case RegistryValueKind.String:
                    case RegistryValueKind.ExpandString:
                        typedVal=entry.InnerText;
                        break;
                    case RegistryValueKind.DWord:
                        typedVal=int.Parse(entry.InnerText,System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case RegistryValueKind.QWord:
                        typedVal=long.Parse(entry.InnerText,System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case RegistryValueKind.Binary:
                        typedVal=Convert.FromBase64String(entry.InnerText);
                        break;
                    case RegistryValueKind.MultiString:{
                        var lines=new List<string>();
                        foreach(XmlNode ln in entry.ChildNodes){
                            if(ln is XmlWhitespace || ln is XmlComment)continue;
                            var lineElem=ln as XmlElement;
                            if(lineElem==null || lineElem.Name!="Line")return 32;
                            lines.Add(lineElem.InnerText);
                        }
                        typedVal=lines.ToArray();
                        break;
                    }
                    default:
                        return 32;
                }
                parsed.Add(new ParsedRegRestoreItem{Name=name,Present=true,Kind=kind,Value=typedVal});
            }
            if(existed && parsed.Count!=OwnedUninstallValues.Length)return 32;

            if(!existed){
                foreach(string name in OwnedUninstallValues)store.DeleteValueIfPresent(name);
                store.DeleteKeyIfEmpty();
                return 0;
            }
            store.EnsureKey();
            foreach(var item in parsed){
                if(!item.Present)store.DeleteValueIfPresent(item.Name);
                else store.SetValue(item.Name,item.Value,item.Kind);
            }
            return 0;
        }catch(Exception ex){
            Log("RestoreUninstallRegistry failed: "+ex.Message);
            return 32;
        }
    }
    static int BackupUninstallRegistry(string outFile){
        return BackupUninstallRegistryCore(new Win32UninstallRegStore(),outFile);
    }
    static int RestoreUninstallRegistry(string backupFile){
        return RestoreUninstallRegistryCore(new Win32UninstallRegStore(),backupFile);
    }
    static string TrimTrailingSepPreserveVolumeRoot(string path){
        if(string.IsNullOrEmpty(path))return path;
        int len=path.Length;
        while(len>0 && path[len-1]=='\\'){
            if(len==3 && path[1]==':')break;
            if(path.StartsWith(@"\\?\Volume{",StringComparison.OrdinalIgnoreCase)){
                int closeBrace=path.IndexOf('}');
                if(closeBrace>0 && len==closeBrace+2)break;
            }
            len--;
        }
        return path.Substring(0,len);
    }
    static bool TryGetFinalVolumePath(string existingDir,out string canonical){
        canonical=null;
        IntPtr h=CreateFileW(existingDir,0,FileShareAll,IntPtr.Zero,OpenExisting,FileFlagBackupSemantics,IntPtr.Zero);
        if(h==InvalidHandleValue || h==IntPtr.Zero)return false;
        try{
            var sb=new StringBuilder(4096);
            uint n=GetFinalPathNameByHandleW(h,sb,(uint)sb.Capacity,VolumeNameGuid);
            if(n==0 || n>=sb.Capacity)return false;
            canonical=TrimTrailingSepPreserveVolumeRoot(sb.ToString());
            return !string.IsNullOrEmpty(canonical);
        }finally{CloseHandle(h);}
    }
    static bool TryResolveCanonicalPath(string rawPath,out string canonical,out bool targetIsReparsePoint){
        canonical=null;
        targetIsReparsePoint=false;
        string norm=NormalizePath(rawPath);
        if(norm==null)return false;

        uint targetAttr=GetFileAttributesW(norm);
        if(targetAttr!=InvalidFileAttributes){
            if((targetAttr & FileAttributeReparsePoint)!=0)targetIsReparsePoint=true;
            if((targetAttr & FileAttributeDirectory)==0)return false;
        }

        var tail=new List<string>();
        string cur=norm;
        while(true){
            uint attr=GetFileAttributesW(cur);
            if(attr!=InvalidFileAttributes){
                if((attr & FileAttributeDirectory)==0)return false;
                break;
            }
            string parent=Path.GetDirectoryName(cur);
            if(string.IsNullOrEmpty(parent) || string.Equals(parent,cur,StringComparison.OrdinalIgnoreCase))return false;
            string leaf=Path.GetFileName(cur);
            if(string.IsNullOrEmpty(leaf))return false;
            tail.Add(leaf);
            cur=parent;
        }

        string baseCanonical;
        if(!TryGetFinalVolumePath(cur,out baseCanonical))return false;
        var sb=new StringBuilder(baseCanonical);
        for(int i=tail.Count-1;i>=0;i--){
            if(sb.Length>0 && sb[sb.Length-1]!='\\')sb.Append('\\');
            sb.Append(tail[i]);
        }
        canonical=TrimTrailingSepPreserveVolumeRoot(sb.ToString());
        return !string.IsNullOrEmpty(canonical);
    }
    static bool IsSameOrSubCanonical(string child,string parent){
        if(string.IsNullOrEmpty(child) || string.IsNullOrEmpty(parent))return false;
        if(string.Equals(child,parent,StringComparison.OrdinalIgnoreCase))return true;
        string prefix=parent.EndsWith("\\",StringComparison.Ordinal)?parent:parent+"\\";
        return child.StartsWith(prefix,StringComparison.OrdinalIgnoreCase);
    }
    static bool IsSamePhysicalDirFailClosed(string dirA,string dirB){
        IntPtr hA=CreateFileW(dirA,0,FileShareAll,IntPtr.Zero,OpenExisting,FileFlagBackupSemantics,IntPtr.Zero);
        if(hA==InvalidHandleValue || hA==IntPtr.Zero)return true;
        try{
            IntPtr hB=CreateFileW(dirB,0,FileShareAll,IntPtr.Zero,OpenExisting,FileFlagBackupSemantics,IntPtr.Zero);
            if(hB==InvalidHandleValue || hB==IntPtr.Zero)return true;
            try{
                BY_HANDLE_FILE_INFORMATION infoA,infoB;
                if(!GetFileInformationByHandle(hA,out infoA) || !GetFileInformationByHandle(hB,out infoB))return true;
                return infoA.VolumeSerialNumber==infoB.VolumeSerialNumber &&
                       infoA.FileIndexHigh==infoB.FileIndexHigh &&
                       infoA.FileIndexLow==infoB.FileIndexLow;
            }finally{CloseHandle(hB);}
        }finally{CloseHandle(hA);}
    }
    static bool IsDirectoryEmpty(string dir){
        try{
            using(var e=Directory.EnumerateFileSystemEntries(dir).GetEnumerator())
                return !e.MoveNext();
        }catch{return false;}
    }
    static bool IsOwnedDualFusionDir(string dir){
        string norm=NormalizePath(dir);
        if(norm==null)return false;
        uint attr=GetFileAttributesW(norm);
        if(attr==InvalidFileAttributes || (attr & FileAttributeDirectory)==0 || (attr & FileAttributeReparsePoint)!=0)
            return false;
        if(File.Exists(Path.Combine(norm,"portable.flag")))return false;
        string exe=Path.Combine(norm,"DualFusion.exe");
        string pri=Path.Combine(norm,"DualFusion.pri");
        if(!File.Exists(exe) || !File.Exists(pri))return false;
        try{
            var fvi=FileVersionInfo.GetVersionInfo(exe);
            return string.Equals(fvi.ProductName,"DualFusion",StringComparison.OrdinalIgnoreCase);
        }catch{return false;}
    }
    static int CheckPaths(string targetDir,string prevDir,string exeDir){
        string normTarget=NormalizePath(targetDir);
        if(!IsAvailableLocalInstallDir(normTarget))return 80;

        string canonTarget;
        bool targetReparse;
        if(!TryResolveCanonicalPath(normTarget,out canonTarget,out targetReparse))return 80;
        if(targetReparse)return 82;

        string canonConfig;
        bool unusedReparse;
        if(TryResolveCanonicalPath(Folder,out canonConfig,out unusedReparse)){
            if(IsSameOrSubCanonical(canonTarget,canonConfig) || IsSameOrSubCanonical(canonConfig,canonTarget))return 80;
        }

        if(!string.IsNullOrWhiteSpace(exeDir)){
            string canonExe;
            if(!TryResolveCanonicalPath(exeDir,out canonExe,out unusedReparse))return 80;
            if(IsSameOrSubCanonical(canonExe,canonTarget))return 80;
        }

        string normPrev=NormalizePath(prevDir);
        if(normPrev!=null){
            string canonPrev;
            bool prevReparse;
            if(!TryResolveCanonicalPath(normPrev,out canonPrev,out prevReparse))return 80;
            if(string.Equals(canonTarget,canonPrev,StringComparison.OrdinalIgnoreCase)){
                if(!string.Equals(normTarget,normPrev,StringComparison.OrdinalIgnoreCase))return 81;
            }else if(IsSameOrSubCanonical(canonTarget,canonPrev) || IsSameOrSubCanonical(canonPrev,canonTarget)){
                return 80;
            }
        }

        uint targetAttr=GetFileAttributesW(normTarget);
        if(targetAttr!=InvalidFileAttributes){
            if((targetAttr & FileAttributeDirectory)==0)return 80;
            if(File.Exists(Path.Combine(normTarget,"portable.flag")))return 80;
            if(!IsDirectoryEmpty(normTarget) && !IsOwnedDualFusionDir(normTarget))return 80;
        }
        return 0;
    }
    static int VerifyPrevCleanup(string prevDir,string instDir){
        string normPrev=NormalizePath(prevDir);
        string normInst=NormalizePath(instDir);
        if(normPrev==null || normInst==null)return 80;
        string canonPrev,canonInst;
        bool prevReparse,instReparse;
        if(!TryResolveCanonicalPath(normPrev,out canonPrev,out prevReparse))return 80;
        if(!TryResolveCanonicalPath(normInst,out canonInst,out instReparse))return 80;
        if(prevReparse || instReparse)return 80;
        if(IsSameOrSubCanonical(canonPrev,canonInst) || IsSameOrSubCanonical(canonInst,canonPrev))return 80;
        if(IsSamePhysicalDirFailClosed(normPrev,normInst))return 80;
        if(!IsOwnedDualFusionDir(normPrev))return 80;
        return 0;
    }

    static bool Installed(string name){
        using(var service=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+name))
            return service!=null;
    }
    static void Verify(int index){
        using(var sha=SHA256.Create())
        using(var file=File.OpenRead(Path.Combine(Temp,Names[index]+".exe"))){
            if(BitConverter.ToString(sha.ComputeHash(file)).Replace("-","")!=Digests[index])
                throw new InvalidDataException(Names[index]+" package hash mismatch");
        }
    }
    static int Dependencies(){
        for(int i=0;i<Names.Length;i++){
            var name=Names[i];
            if(Installed(name)){Log(name+" present, skipped");continue;}
            Verify(i);
            var start=new ProcessStartInfo(Path.Combine(Temp,name+".exe"),"/exenoui /qn /norestart REBOOT=ReallySuppress"){
                WorkingDirectory=Temp,UseShellExecute=true,Verb="runas"
            };
            using(var setup=Process.Start(start)){
                setup.WaitForExit();
                Log(name+" setup exit "+setup.ExitCode);
                if(setup.ExitCode!=0 && setup.ExitCode!=3010)return setup.ExitCode;
                if(!Installed(name))return 1603;
            }
        }
        return 0;
    }

    delegate bool EnumProc(IntPtr h,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc,IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder s,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,StringBuilder s,int size);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    static IntPtr Window(int pid,string type,string title){
        IntPtr found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr h,IntPtr data){
            int owner;
            GetWindowThreadProcessId(h,out owner);
            if(owner!=pid)return true;
            var text=new StringBuilder(256);
            GetClassName(h,text,256);
            if(text.ToString()!=type)return true;
            if(title!=null){
                GetWindowText(h,text,256);
                if(text.ToString()!=title)return true;
            }else if(!IsWindowVisible(h))return true;
            found=h;return false;
        },IntPtr.Zero);
        return found;
    }
    static bool InvokeItem(IntPtr root,int pid,string label,string automationId){
        if(root==IntPtr.Zero)return false;
        var element=AutomationElement.FromHandle(root);
        if(element==null || element.Current.ProcessId!=pid)return false;
        var condition=new OrCondition(new PropertyCondition(AutomationElement.NameProperty,label),
            new PropertyCondition(AutomationElement.AutomationIdProperty,automationId));
        foreach(AutomationElement item in element.FindAll(TreeScope.Descendants,condition)){
            if(item.Current.ProcessId!=pid || !item.Current.IsEnabled || item.Current.IsOffscreen)continue;
            object pattern;
            if(item.TryGetCurrentPattern(InvokePattern.Pattern,out pattern)){
                Log("Invoke "+label+" on "+pid);
                ((InvokePattern)pattern).Invoke();return true;
            }
            if(label=="更多操作" && item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern,out pattern)){
                ((ExpandCollapsePattern)pattern).Expand();return true;
            }
        }
        return false;
    }
    static bool LegacyExit(int pid){
        var quick=Window(pid,"WinUIDesktopWin32WindowClass","DualFusion · 快捷面板");
        if(quick==IntPtr.Zero)return false;
        var full=Window(pid,"WinUIDesktopWin32WindowClass","DualFusion · 完整面板");
        var visible=IsWindowVisible(quick)?quick:full;
        try{
            if(visible!=IntPtr.Zero && IsWindowVisible(visible) && InvokeItem(visible,pid,"更多操作","MoreActions")){
                for(int i=0;i<15;i++){
                    Thread.Sleep(80);
                    var flyout=Window(pid,"Microsoft.UI.Content.PopupWindowSiteBridge",null);
                    if(InvokeItem(flyout,pid,"退出 DualFusion","Quit") ||
                       InvokeItem(visible,pid,"退出 DualFusion","Quit"))return true;
                }
            }
        }catch(Exception ex){Log("Panel exit: "+ex.GetType().Name);}
        if(Window(pid,"#32768",null)!=IntPtr.Zero){
            Log("DualFusion tray already open, waiting for manual exit.");
            return true;
        }
        if(!PostMessage(quick,0x8041,(IntPtr)1,(IntPtr)0x205))return false;
        for(int i=0;i<30;i++){
            Thread.Sleep(50);
            var popup=Window(pid,"#32768",null);
            if(popup==IntPtr.Zero)continue;
            try{
                if(InvokeItem(popup,pid,"退出","LegacyTrayExit"))return true;
            }catch(Exception ex){Log("Tray exit: "+ex.GetType().Name);break;}
        }
        Log("Legacy exit unavailable. Waiting for the tray exit command.");
        return true;
    }
    [DllImport("kernel32.dll")]static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]static extern bool QueryFullProcessImageName(IntPtr handle,int flags,StringBuilder path,ref int size);
    [DllImport("advapi32.dll")]static extern bool OpenProcessToken(IntPtr handle,int access,out IntPtr token);
    [DllImport("advapi32.dll")]static extern bool GetTokenInformation(IntPtr token,int info,out int value,int size,out int length);

    static bool IsCurrentProcessAdmin(){
        using(var identity=WindowsIdentity.GetCurrent()){
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    static int CheckLevel(string[] appPaths,string prevDir,string targetDir){
        if(IsCurrentProcessAdmin())return 0;
        foreach(var p in Process.GetProcessesByName("DualFusion")){
            using(p){
                try{if(p.SessionId!=Process.GetCurrentProcess().SessionId)continue;}
                catch(InvalidOperationException){continue;}
                var handle=OpenProcess(4096,false,p.Id);
                if(handle==IntPtr.Zero)continue;
                try{
                    int size=32768;
                    var path=new StringBuilder(size);
                    if(!QueryFullProcessImageName(handle,0,path,ref size) || !MatchesAny(path.ToString(),appPaths))continue;
                    IntPtr token;
                    if(!OpenProcessToken(handle,8,out token))return 32;
                    try{
                        int elevation,length;
                        if(!GetTokenInformation(token,20,out elevation,4,out length))return 32;
                        if(elevation!=0)return 740;
                    }finally{CloseHandle(token);}
                }finally{CloseHandle(handle);}
            }
        }
        string prevExe=AppExeFromDir(prevDir);
        string targetExe=AppExeFromDir(targetDir);
        if(prevExe!=null && targetExe!=null && !string.Equals(prevExe,targetExe,StringComparison.OrdinalIgnoreCase)){
            int taskProbe=ProbeTaskSyncNeedsElevation(prevExe);
            if(taskProbe!=0)return taskProbe;
        }
        return 0;
    }
    static bool Ours(Process p,string[] appPaths){
        try{
            return p.SessionId==Process.GetCurrentProcess().SessionId &&
                MatchesAny(p.MainModule.FileName,appPaths);
        }catch(System.ComponentModel.Win32Exception){return false;}
        catch(InvalidOperationException){return false;}
    }
    static int Prepare(string[] appPaths){
        var running=Process.GetProcessesByName("DualFusion").Where(p=>Ours(p,appPaths)).ToArray();
        if(running.Length==0){Log("No installed process running");return 0;}
        Log("Installed processes: "+string.Join(", ",running.Select(p=>p.Id.ToString())));
        bool paused=false,requested=false;
        foreach(var p in running){
            if(p.HasExited)continue;
            EventWaitHandle signal;
            if(EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Update."+p.Id,out signal)){
                using(signal)
                using(var ack=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\DualFusion.Paused."+p.Id)){
                    Log("Requesting graceful shutdown "+p.Id);
                    requested=true;
                    signal.Set();
                    if(!p.WaitForExit(15000)){signal.Reset();return 32;}
                    if(ack.WaitOne(0))paused=true;
                }
            }
        }
        if(!requested){
            foreach(var p in running){
                if(p.HasExited)continue;
                string exePath=null;
                try{exePath=p.MainModule.FileName;}catch{}
                if(string.IsNullOrEmpty(exePath) || !File.Exists(exePath))continue;
                var version=FileVersionInfo.GetVersionInfo(exePath);
                if(version.FileMajorPart!=2 || version.FileMinorPart>4)return 32;
                if(LegacyExit(p.Id) || p.HasExited){requested=true;break;}
            }
        }
        if(!requested)return 32;
        foreach(var p in running)if(!p.WaitForExit(20000)){
            Log("Exit timeout, version unchanged. Close DualFusion from the tray before retrying.");
            return 32;
        }
        Log("Stopped installed app and guard, paused="+paused);
        return paused?11:10;
    }
    static Version Order(string label){
        var parts=label.Split('+')[0].Split(new[]{"-preview."},StringSplitOptions.None);
        var core=new Version(parts[0]);
        int revision=parts.Length==1?65535:int.Parse(parts[1]);
        if(parts.Length>2 || revision<1 || (parts.Length==2 && revision>65534))throw new InvalidDataException();
        return new Version(core.Major,core.Minor,core.Build,revision);
    }
    static bool InstalledVersion(string appExe,string expected){
        var version=FileVersionInfo.GetVersionInfo(appExe);
        return Order(version.ProductVersion)==Order(expected);
    }
    static int Start(string appExe,bool paused,string expected){
        if(!File.Exists(appExe) || !InstalledVersion(appExe,expected)){Log("Installed app version mismatch at "+appExe);return 31;}
        string[] selfOnly=new[]{appExe};
        using(var app=Process.Start(new ProcessStartInfo(appExe,paused?"--tray --setup-start --paused":"--tray --setup-start"){
            UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(appExe)
        })){
            for(int i=0;i<150;i++){
                if(app.WaitForExit(100)){Log("Launch exited "+app.ExitCode);return 31;}
                EventWaitHandle signal;
                if(EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Update."+app.Id,out signal)){
                    signal.Dispose();
                    if(app.WaitForExit(800) || !Ours(app,selfOnly) || !InstalledVersion(appExe,expected))return 31;
                    Log("Ready in tray, version="+expected+", pid="+app.Id+", path="+appExe);return 0;
                }
            }
            Log("Startup acknowledgement timed out");return 1460;
        }
    }
    static Exception Unwrap(Exception ex){
        var tie=ex as TargetInvocationException;
        return tie!=null && tie.InnerException!=null?tie.InnerException:ex;
    }
    static bool IsAbsent(Exception ex){
        var inner=Unwrap(ex);
        return inner is FileNotFoundException || inner is DirectoryNotFoundException ||
            inner.HResult==HrFileNotFound || inner.HResult==HrPathNotFound;
    }
    static bool IsAccessDenied(Exception ex){
        var inner=Unwrap(ex);
        return inner is UnauthorizedAccessException || inner.HResult==HrAccessDenied;
    }
    static void ReleaseCom(object obj){
        if(obj!=null && Marshal.IsComObject(obj)){
            try{Marshal.FinalReleaseComObject(obj);}catch{}
        }
    }
    static string LeafNameForSid(string sid){
        var sb=new StringBuilder(sid.Length);
        foreach(char c in sid)if(char.IsLetterOrDigit(c) || c=='-')sb.Append(c);
        return sb.Length>0?"AutoStart-"+sb.ToString():"AutoStart";
    }
    static bool ParseEnabledFlag(object comValue,string xml){
        if(comValue is bool)return (bool)comValue;
        if(comValue is short)return (short)comValue!=0;
        if(comValue is int)return (int)comValue!=0;
        if(!string.IsNullOrWhiteSpace(xml)){
            try{
                var doc=new XmlDocument{XmlResolver=null};
                doc.LoadXml(xml);
                var settingsNodes=doc.GetElementsByTagName("Settings");
                if(settingsNodes.Count>0){
                    foreach(XmlNode child in settingsNodes[0].ChildNodes){
                        if(string.Equals(child.LocalName,"Enabled",StringComparison.OrdinalIgnoreCase)){
                            string v=(child.InnerText??"").Trim();
                            if(string.Equals(v,"false",StringComparison.OrdinalIgnoreCase) || v=="0")return false;
                            return true;
                        }
                    }
                }
            }catch{}
        }
        return true;
    }
    static bool TaskXmlMatchesExe(string xml,string expectedExe){
        if(string.IsNullOrWhiteSpace(xml))return false;
        var doc=new XmlDocument{XmlResolver=null};
        doc.LoadXml(xml);
        var commands=doc.GetElementsByTagName("Command");
        for(int i=0;i<commands.Count;i++){
            var cmdNode=commands[i];
            if(cmdNode.ParentNode==null || !string.Equals(cmdNode.ParentNode.LocalName,"Exec",StringComparison.OrdinalIgnoreCase))continue;
            string current=NormalizePath(cmdNode.InnerText);
            if(string.Equals(current,expectedExe,StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    static string SetTaskEnabledInXml(string xml,bool enabled){
        var doc=new XmlDocument{XmlResolver=null};
        doc.LoadXml(xml);
        var root=doc.DocumentElement;
        if(root==null)return xml;
        XmlElement settings=null;
        foreach(XmlNode child in root.ChildNodes){
            if(child is XmlElement && string.Equals(child.LocalName,"Settings",StringComparison.OrdinalIgnoreCase)){
                settings=(XmlElement)child;break;
            }
        }
        if(settings==null){
            settings=doc.CreateElement("Settings",root.NamespaceURI);
            root.AppendChild(settings);
        }
        XmlElement enabledNode=null;
        foreach(XmlNode child in settings.ChildNodes){
            if(child is XmlElement && string.Equals(child.LocalName,"Enabled",StringComparison.OrdinalIgnoreCase)){
                enabledNode=(XmlElement)child;break;
            }
        }
        if(enabledNode==null){
            enabledNode=doc.CreateElement("Enabled",settings.NamespaceURI);
            settings.AppendChild(enabledNode);
        }
        enabledNode.InnerText=enabled?"true":"false";
        return doc.OuterXml;
    }
    static bool TryRewriteTaskXml(string xml,string oldExe,string newExe,out string updatedXml){
        updatedXml=null;
        if(string.IsNullOrWhiteSpace(xml))return false;
        var doc=new XmlDocument{XmlResolver=null};
        doc.LoadXml(xml);
        var commands=doc.GetElementsByTagName("Command");
        bool matched=false;
        for(int i=0;i<commands.Count;i++){
            var cmdNode=commands[i];
            if(cmdNode.ParentNode==null || !string.Equals(cmdNode.ParentNode.LocalName,"Exec",StringComparison.OrdinalIgnoreCase))continue;
            string current=NormalizePath(cmdNode.InnerText);
            if(!string.Equals(current,oldExe,StringComparison.OrdinalIgnoreCase))continue;
            cmdNode.InnerText=newExe;
            XmlNode workNode=null;
            foreach(XmlNode child in cmdNode.ParentNode.ChildNodes){
                if(string.Equals(child.LocalName,"WorkingDirectory",StringComparison.OrdinalIgnoreCase)){workNode=child;break;}
            }
            string newDir=Path.GetDirectoryName(newExe)??"";
            if(workNode==null){
                var elem=doc.CreateElement("WorkingDirectory",cmdNode.ParentNode.NamespaceURI);
                elem.InnerText=newDir;
                cmdNode.ParentNode.AppendChild(elem);
            }else{
                workNode.InnerText=newDir;
            }
            matched=true;
        }
        if(!matched)return false;
        updatedXml=doc.OuterXml;
        return true;
    }
    sealed class TaskSnapshotItem {
        public string Name;
        public string OriginalXml;
        public bool Enabled;
    }
    sealed class TaskMigrationPlan {
        public bool HasWork;
        public string RegisterName;
        public string RegisterXml;
        public string DeleteName;
        public bool TargetOriginallyExisted;
        public List<TaskSnapshotItem> AffectedOriginals=new List<TaskSnapshotItem>();
    }
    interface ITaskFolderStore {
        TaskSnapshotItem TryGetTask(string name);
        void RegisterTask(string name,string xml);
        void DeleteTask(string name);
    }
    sealed class ComTaskFolderStore : ITaskFolderStore {
        readonly object folder;
        public ComTaskFolderStore(object folder){this.folder=folder;}
        public TaskSnapshotItem TryGetTask(string name){
            object task=null;
            try{
                try{
                    task=folder.GetType().InvokeMember("GetTask",BindingFlags.InvokeMethod,null,folder,new object[]{name});
                }catch(Exception ex){
                    if(IsAbsent(ex))return null;
                    throw;
                }
                if(task==null)return null;
                string xml=task.GetType().InvokeMember("Xml",BindingFlags.GetProperty,null,task,null) as string;
                if(string.IsNullOrWhiteSpace(xml))throw new InvalidDataException("Empty XML for task "+name);
                object enabledVal=task.GetType().InvokeMember("Enabled",BindingFlags.GetProperty,null,task,null);
                return new TaskSnapshotItem{Name=name,OriginalXml=xml,Enabled=ParseEnabledFlag(enabledVal,xml)};
            }finally{
                ReleaseCom(task);
            }
        }
        public void RegisterTask(string name,string xml){
            object reg=null;
            try{
                reg=folder.GetType().InvokeMember("RegisterTask",BindingFlags.InvokeMethod,null,folder,
                    new object[]{name,xml,TaskCreateOrUpdate,null,null,TaskLogonInteractiveToken,null});
                if(reg==null)throw new InvalidOperationException("RegisterTask returned null for "+name);
            }finally{
                ReleaseCom(reg);
            }
        }
        public void DeleteTask(string name){
            try{folder.GetType().InvokeMember("DeleteTask",BindingFlags.InvokeMethod,null,folder,new object[]{name,0});}
            catch(Exception ex){
                if(!IsAbsent(ex))throw;
            }
        }
    }
    // Pure, deterministic migration planner preserving effective enabled state (OR across coexisting matching tasks),
    // never overwriting a non-matching existing SID-scoped primary task, and recording ONLY the mutated/deleted originals
    // so rollback and compensation never rewrite untouched tasks.
    static TaskMigrationPlan PlanTaskMigration(string leafName,TaskSnapshotItem primary,TaskSnapshotItem legacy,string oldExe,string newExe){
        var plan=new TaskMigrationPlan();
        bool primaryMatchesOld=primary!=null && TaskXmlMatchesExe(primary.OriginalXml,oldExe);
        bool primaryMatchesNew=primary!=null && TaskXmlMatchesExe(primary.OriginalXml,newExe);
        bool legacyMatchesOld=legacy!=null && TaskXmlMatchesExe(legacy.OriginalXml,oldExe);

        if(!primaryMatchesOld && !legacyMatchesOld)return plan;

        // If a SID-scoped primary exists and points to something OTHER than oldExe/newExe, never overwrite or roll it back:
        // update legacy AutoStart in place and record ONLY legacy in AffectedOriginals.
        if(primary!=null && !primaryMatchesOld && !primaryMatchesNew){
            string legXml;
            if(!TryRewriteTaskXml(legacy.OriginalXml,oldExe,newExe,out legXml))return plan;
            plan.HasWork=true;
            plan.RegisterName=legacy.Name;
            plan.RegisterXml=legXml;
            plan.DeleteName=null;
            plan.TargetOriginallyExisted=true;
            plan.AffectedOriginals.Add(legacy);
            return plan;
        }

        // Consolidate onto leafName while preserving effective enabled state (active legacy + disabled primary => enabled).
        bool effectiveEnabled=(primaryMatchesOld && primary.Enabled) ||
                              (primaryMatchesNew && primary.Enabled) ||
                              (legacyMatchesOld && legacy.Enabled);
        string targetXml;
        if(primaryMatchesOld){
            if(!TryRewriteTaskXml(primary.OriginalXml,oldExe,newExe,out targetXml))return plan;
        }else if(primaryMatchesNew){
            targetXml=primary.OriginalXml;
        }else{
            if(!TryRewriteTaskXml(legacy.OriginalXml,oldExe,newExe,out targetXml))return plan;
        }
        targetXml=SetTaskEnabledInXml(targetXml,effectiveEnabled);

        plan.HasWork=true;
        plan.RegisterName=leafName;
        plan.RegisterXml=targetXml;
        plan.DeleteName=(legacyMatchesOld && !string.Equals(legacy.Name,leafName,StringComparison.OrdinalIgnoreCase))?legacy.Name:null;
        plan.TargetOriginallyExisted=primary!=null;
        if(primary!=null)plan.AffectedOriginals.Add(primary);
        if(plan.DeleteName!=null && legacy!=null)plan.AffectedOriginals.Add(legacy);
        return plan;
    }
    static int ProbeTaskSyncNeedsElevation(string oldExe){
        string sid="";
        using(var id=WindowsIdentity.GetCurrent())sid=id.User!=null?id.User.Value:"";
        if(string.IsNullOrEmpty(sid))return 0;
        string leaf=LeafNameForSid(sid);
        string[] candidates=leaf=="AutoStart"?new[]{"AutoStart"}:new[]{leaf,"AutoStart"};

        object svc=null,folder=null;
        try{
            var svcType=Type.GetTypeFromProgID("Schedule.Service");
            if(svcType==null)return 32;
            svc=Activator.CreateInstance(svcType);
            if(svc==null)return 32;
            svcType.InvokeMember("Connect",BindingFlags.InvokeMethod,null,svc,null);
            try{
                folder=svcType.InvokeMember("GetFolder",BindingFlags.InvokeMethod,null,svc,new object[]{@"\DualFusion"});
            }catch(Exception ex){
                if(IsAbsent(ex))return 0;
                if(IsAccessDenied(ex))return 740;
                Log("ProbeTaskSync GetFolder failed: "+Unwrap(ex).Message);
                return 32;
            }
            if(folder==null)return 0;

            foreach(var name in candidates){
                object task=null;
                try{
                    try{
                        task=folder.GetType().InvokeMember("GetTask",BindingFlags.InvokeMethod,null,folder,new object[]{name});
                    }catch(Exception ex){
                        if(IsAbsent(ex))continue;
                        if(IsAccessDenied(ex))return 740;
                        Log("ProbeTaskSync GetTask("+name+") failed: "+Unwrap(ex).Message);
                        return 32;
                    }
                    if(task==null)continue;
                    string xml=task.GetType().InvokeMember("Xml",BindingFlags.GetProperty,null,task,null) as string;
                    if(TaskXmlMatchesExe(xml,oldExe))return 740;
                }catch(Exception ex){
                    if(IsAccessDenied(ex))return 740;
                    Log("ProbeTaskSync inspect("+name+") failed: "+Unwrap(ex).Message);
                    return 32;
                }finally{
                    ReleaseCom(task);
                }
            }
            return 0;
        }catch(Exception ex){
            if(IsAccessDenied(ex))return 740;
            Log("ProbeTaskSync error: "+Unwrap(ex).Message);
            return 32;
        }finally{
            ReleaseCom(folder);
            ReleaseCom(svc);
        }
    }
    // Atomically reserves snapshotFile via FileMode.CreateNew so a colliding pre-existing recovery record
    // can NEVER be overwritten or deleted by another transaction.
    static void SaveTaskSnapshot(string snapshotFile,string targetLeaf,bool leafOriginallyExisted,List<TaskSnapshotItem> items,out bool createdFile){
        createdFile=false;
        if(string.IsNullOrWhiteSpace(snapshotFile))throw new ArgumentException("snapshotFile is required");
        string dir=Path.GetDirectoryName(snapshotFile);
        if(!string.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
        var doc=new XmlDocument{XmlResolver=null};
        var root=doc.CreateElement("DualFusionTaskRollback");
        root.SetAttribute("targetLeaf",targetLeaf);
        root.SetAttribute("leafExisted",leafOriginallyExisted?"1":"0");
        foreach(var item in items){
            var entry=doc.CreateElement("Task");
            entry.SetAttribute("name",item.Name);
            entry.InnerText=item.OriginalXml;
            root.AppendChild(entry);
        }
        doc.AppendChild(root);
        byte[] bytes=new UTF8Encoding(false).GetBytes(doc.OuterXml);
        using(var fs=new FileStream(snapshotFile,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            createdFile=true;
            fs.Write(bytes,0,bytes.Length);
            fs.Flush(true);
        }
    }
    static bool RestoreTasksInStore(ITaskFolderStore store,string targetLeaf,bool leafOriginallyExisted,List<TaskSnapshotItem> originals){
        bool allOk=true;
        if(!leafOriginallyExisted && !string.IsNullOrWhiteSpace(targetLeaf)){
            try{store.DeleteTask(targetLeaf);}
            catch(Exception ex){
                if(!IsAbsent(ex)){
                    Log("RestoreTask DeleteTask("+targetLeaf+") failed: "+Unwrap(ex).Message);
                    allOk=false;
                }
            }
        }
        foreach(var item in originals){
            try{
                store.RegisterTask(item.Name,item.OriginalXml);
            }catch(Exception ex){
                Log("RestoreTask RegisterTask("+item.Name+") failed: "+Unwrap(ex).Message);
                allOk=false;
            }
        }
        return allOk;
    }
    // Two-phase transactional Task Scheduler migration core:
    // Phase 1 reads candidate tasks without mutation and computes affected-only plan.
    // Phase 2 writes the durable per-transaction snapshot BEFORE mutating Task Scheduler, applies plan,
    // and compensates ONLY affected task identities on error.
    // Exit codes:
    //   0  = no matching task existed (snapshotFile NOT created)
    //   20 = migrated cleanly (durable snapshotFile retained until caller commits or restores)
    //   21 = partial mutation AND internal compensation failed (durable snapshotFile preserved)
    //   5  = access denied (zero remaining partial mutation; snapshotFile cleaned up)
    //   32 = failure (zero remaining partial mutation; snapshotFile cleaned up)
    static int SyncElevatedTaskCore(ITaskFolderStore store,string leaf,string oldExe,string newExe,string snapshotFile){
        if(string.IsNullOrWhiteSpace(snapshotFile))return 87;
        TaskSnapshotItem primarySnap=null,legacySnap=null;
        try{
            primarySnap=store.TryGetTask(leaf);
            if(!string.Equals(leaf,"AutoStart",StringComparison.OrdinalIgnoreCase))
                legacySnap=store.TryGetTask("AutoStart");
        }catch(Exception ex){
            if(IsAccessDenied(ex))return 5;
            Log("SyncTask inspect failed: "+Unwrap(ex).Message);
            return 32;
        }

        var plan=PlanTaskMigration(leaf,primarySnap,legacySnap,oldExe,newExe);
        if(!plan.HasWork)return 0;

        bool mutated=false;
        bool createdSnapshot=false;
        try{
            SaveTaskSnapshot(snapshotFile,plan.RegisterName,plan.TargetOriginallyExisted,plan.AffectedOriginals,out createdSnapshot);

            store.RegisterTask(plan.RegisterName,plan.RegisterXml);
            mutated=true;

            if(!string.IsNullOrEmpty(plan.DeleteName))
                store.DeleteTask(plan.DeleteName);

            Log("Synced elevated startup task ("+plan.RegisterName+"): "+oldExe+" -> "+newExe);
            return 20;
        }catch(Exception ex){
            int errCode=IsAccessDenied(ex)?5:32;
            Log("SyncTask apply failed ("+errCode+"): "+Unwrap(ex).Message);
            if(mutated){
                bool compensated=RestoreTasksInStore(store,plan.RegisterName,plan.TargetOriginallyExisted,plan.AffectedOriginals);
                Log("SyncTask internal compensation ok="+compensated);
                if(!compensated){
                    // Keep this transaction's durable snapshot on disk and signal partial failure distinctly.
                    return 21;
                }
            }
            // Only delete snapshotFile if THIS transaction exclusively created it via FileMode.CreateNew.
            if(createdSnapshot){
                try{if(File.Exists(snapshotFile))File.Delete(snapshotFile);}catch{}
            }
            return errCode;
        }
    }
    static int SyncElevatedTask(string oldDir,string newDir,string snapshotFile,string explicitSid){
        string oldExe=AppExeFromDir(oldDir);
        string newExe=AppExeFromDir(newDir);
        if(oldExe==null || newExe==null || string.Equals(oldExe,newExe,StringComparison.OrdinalIgnoreCase))return 0;
        if(string.IsNullOrWhiteSpace(snapshotFile))return 87;
        string sid=explicitSid;
        if(string.IsNullOrWhiteSpace(sid)){
            using(var id=WindowsIdentity.GetCurrent())sid=id.User!=null?id.User.Value:"";
        }else{
            sid=sid.Trim();
        }
        if(string.IsNullOrEmpty(sid))return 32;
        string leaf=LeafNameForSid(sid);

        object svc=null,folder=null;
        try{
            var svcType=Type.GetTypeFromProgID("Schedule.Service");
            if(svcType==null){Log("SyncTask: Schedule.Service unavailable");return 32;}
            svc=Activator.CreateInstance(svcType);
            if(svc==null){Log("SyncTask: Schedule.Service activation failed");return 32;}
            svcType.InvokeMember("Connect",BindingFlags.InvokeMethod,null,svc,null);
            try{
                folder=svcType.InvokeMember("GetFolder",BindingFlags.InvokeMethod,null,svc,new object[]{@"\DualFusion"});
            }catch(Exception ex){
                if(IsAbsent(ex))return 0;
                if(IsAccessDenied(ex))return 5;
                Log("SyncTask GetFolder failed: "+Unwrap(ex).Message);
                return 32;
            }
            if(folder==null)return 0;
            return SyncElevatedTaskCore(new ComTaskFolderStore(folder),leaf,oldExe,newExe,snapshotFile);
        }catch(Exception ex){
            if(IsAccessDenied(ex))return 5;
            Log("SyncTask error: "+Unwrap(ex).Message);
            return 32;
        }finally{
            ReleaseCom(folder);
            ReleaseCom(svc);
        }
    }
    static int RestoreTaskSnapshotCore(ITaskFolderStore store,string snapshotFile){
        if(string.IsNullOrWhiteSpace(snapshotFile) || !File.Exists(snapshotFile)){
            Log("RestoreTaskSnapshot failed: required snapshot missing ("+(snapshotFile??"null")+")");
            return 32;
        }
        try{
            var doc=new XmlDocument{XmlResolver=null};
            doc.LoadXml(File.ReadAllText(snapshotFile,Encoding.UTF8));
            var root=doc.DocumentElement;
            if(root==null || root.Name!="DualFusionTaskRollback")return 32;
            string targetLeaf=root.GetAttribute("targetLeaf");
            string leafExistedAttr=root.GetAttribute("leafExisted");
            if(string.IsNullOrWhiteSpace(targetLeaf) || (leafExistedAttr!="0" && leafExistedAttr!="1"))return 32;
            bool leafExisted=(leafExistedAttr=="1");

            // Strictly validate ALL snapshot task entries BEFORE invoking any store mutation.
            var originals=new List<TaskSnapshotItem>();
            var seenNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(XmlNode node in root.ChildNodes){
                if(node is XmlWhitespace || node is XmlComment)continue;
                var elem=node as XmlElement;
                if(elem==null || elem.Name!="Task")return 32;
                string taskName=elem.GetAttribute("name");
                string taskXml=elem.InnerText;
                if(string.IsNullOrWhiteSpace(taskName) || !seenNames.Add(taskName) || string.IsNullOrWhiteSpace(taskXml))return 32;
                var checkDoc=new XmlDocument{XmlResolver=null};
                checkDoc.LoadXml(taskXml);
                if(checkDoc.DocumentElement==null)return 32;
                originals.Add(new TaskSnapshotItem{Name=taskName,OriginalXml=taskXml});
            }
            if(originals.Count==0)return 32;
            if(leafExisted && !seenNames.Contains(targetLeaf))return 32;

            bool ok=RestoreTasksInStore(store,targetLeaf,leafExisted,originals);
            Log("Restored elevated startup task snapshot ok="+ok);
            if(ok){
                try{File.Delete(snapshotFile);}catch{}
                return 0;
            }
            return 32;
        }catch(Exception ex){
            Log("RestoreTaskSnapshot error: "+Unwrap(ex).Message);
            return IsAccessDenied(ex)?5:32;
        }
    }
    static int RestoreTaskSnapshot(string snapshotFile){
        if(string.IsNullOrWhiteSpace(snapshotFile) || !File.Exists(snapshotFile)){
            Log("RestoreTaskSnapshot failed: required snapshot missing ("+(snapshotFile??"null")+")");
            return 32;
        }
        object svc=null,folder=null;
        try{
            var svcType=Type.GetTypeFromProgID("Schedule.Service");
            if(svcType==null){Log("RestoreTaskSnapshot: Schedule.Service unavailable");return 32;}
            svc=Activator.CreateInstance(svcType);
            if(svc==null){Log("RestoreTaskSnapshot: Schedule.Service activation failed");return 32;}
            svcType.InvokeMember("Connect",BindingFlags.InvokeMethod,null,svc,null);
            folder=svcType.InvokeMember("GetFolder",BindingFlags.InvokeMethod,null,svc,new object[]{@"\DualFusion"});
            if(folder==null){Log("RestoreTaskSnapshot: \\DualFusion folder missing");return 32;}
            return RestoreTaskSnapshotCore(new ComTaskFolderStore(folder),snapshotFile);
        }catch(Exception ex){
            Log("RestoreTaskSnapshot error: "+Unwrap(ex).Message);
            return IsAccessDenied(ex)?5:32;
        }finally{
            ReleaseCom(folder);
            ReleaseCom(svc);
        }
    }
    sealed class InMemoryRegEntry {
        public object Value;
        public RegistryValueKind Kind;
    }
    sealed class MockUninstallRegStore : IUninstallRegStore {
        public bool Exists;
        public readonly Dictionary<string,InMemoryRegEntry> Values=new Dictionary<string,InMemoryRegEntry>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ChildSubKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool KeyExists(){return Exists;}
        public bool TryGetValue(string name,out object value,out RegistryValueKind kind){
            InMemoryRegEntry e;
            if(Exists && Values.TryGetValue(name,out e)){value=e.Value;kind=e.Kind;return true;}
            value=null;kind=RegistryValueKind.Unknown;return false;
        }
        public void EnsureKey(){Exists=true;}
        public void SetValue(string name,object value,RegistryValueKind kind){
            Exists=true;
            Values[name]=new InMemoryRegEntry{Value=value,Kind=kind};
        }
        public void DeleteValueIfPresent(string name){
            if(Exists)Values.Remove(name);
        }
        public void DeleteKeyIfEmpty(){
            if(Exists && Values.Count==0 && ChildSubKeys.Count==0)Exists=false;
        }
    }
    sealed class MockTaskFolderStore : ITaskFolderStore {
        public readonly Dictionary<string,TaskSnapshotItem> Tasks=new Dictionary<string,TaskSnapshotItem>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> MutatedLog=new List<string>();
        public Func<string,string,Exception> OnRegister;
        public Func<string,Exception> OnDelete;
        public TaskSnapshotItem TryGetTask(string name){
            TaskSnapshotItem item;
            return Tasks.TryGetValue(name,out item)?item:null;
        }
        public void RegisterTask(string name,string xml){
            MutatedLog.Add("REG:"+name);
            if(OnRegister!=null){var ex=OnRegister(name,xml);if(ex!=null)throw ex;}
            Tasks[name]=new TaskSnapshotItem{Name=name,OriginalXml=xml,Enabled=ParseEnabledFlag(null,xml)};
        }
        public void DeleteTask(string name){
            MutatedLog.Add("DEL:"+name);
            if(OnDelete!=null){var ex=OnDelete(name);if(ex!=null)throw ex;}
            Tasks.Remove(name);
        }
    }
    // Pure deterministic self-test invoked during installer/Build.ps1 covering:
    // - All task migration planning permutations & affected-only rollback scoping
    // - Full transactional SyncElevatedTaskCore + internal compensation (success & failure)
    // - External RestoreTaskSnapshotCore (missing snapshot, failure preservation, transaction-scoped cleanup)
    // - Non-destructive registry backup/restore preserving child subkeys, unrelated values, & exact value kinds
    // - UTF-16LE CJK round-trip
    static int RunSelfTest(){
        Func<string,bool,string> makeXml=(exe,en)=>
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Settings><Enabled>"+
            (en?"true":"false")+"</Enabled></Settings><Actions><Exec><Command>"+System.Security.SecurityElement.Escape(exe)+
            "</Command><Arguments>--login</Arguments><WorkingDirectory>"+System.Security.SecurityElement.Escape(Path.GetDirectoryName(exe))+
            "</WorkingDirectory></Exec></Actions></Task>";
        const string leaf="AutoStart-S-1-5-21-1000";
        const string oldExe=@"C:\旧目录\DualFusion\DualFusion.exe";
        const string newExe=@"D:\游戏工具\DualFusion\DualFusion.exe";
        const string otherExe=@"C:\Other\Custom.exe";

        // 1. Disabled SID-scoped primary + Enabled legacy AutoStart (both matching oldExe) -> consolidated enabled leaf + delete legacy
        var p1=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(oldExe,false),Enabled=false},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true},
            oldExe,newExe);
        if(!p1.HasWork || p1.RegisterName!=leaf || p1.DeleteName!="AutoStart" || p1.AffectedOriginals.Count!=2 ||
           !TaskXmlMatchesExe(p1.RegisterXml,newExe) || !ParseEnabledFlag(null,p1.RegisterXml))
            throw new InvalidOperationException("self-test 1 failed (disabled primary + enabled legacy)");

        // 2. Enabled SID-scoped primary + Disabled legacy AutoStart -> consolidated enabled leaf + delete legacy
        var p2=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(oldExe,true),Enabled=true},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,false),Enabled=false},
            oldExe,newExe);
        if(!p2.HasWork || p2.RegisterName!=leaf || p2.DeleteName!="AutoStart" || p2.AffectedOriginals.Count!=2 ||
           !TaskXmlMatchesExe(p2.RegisterXml,newExe) || !ParseEnabledFlag(null,p2.RegisterXml))
            throw new InvalidOperationException("self-test 2 failed (enabled primary + disabled legacy)");

        // 3. Both disabled -> consolidated disabled leaf + delete legacy
        var p3=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(oldExe,false),Enabled=false},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,false),Enabled=false},
            oldExe,newExe);
        if(!p3.HasWork || p3.RegisterName!=leaf || p3.DeleteName!="AutoStart" ||
           !TaskXmlMatchesExe(p3.RegisterXml,newExe) || ParseEnabledFlag(null,p3.RegisterXml))
            throw new InvalidOperationException("self-test 3 failed (both disabled)");

        // 4. Non-matching SID-scoped primary + matching legacy -> MUST NOT overwrite or snapshot primary; updates ONLY legacy!
        var p4=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(otherExe,true),Enabled=true},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true},
            oldExe,newExe);
        if(!p4.HasWork || p4.RegisterName!="AutoStart" || p4.DeleteName!=null ||
           p4.AffectedOriginals.Count!=1 || p4.AffectedOriginals[0].Name!="AutoStart" ||
           !TaskXmlMatchesExe(p4.RegisterXml,newExe) || !ParseEnabledFlag(null,p4.RegisterXml))
            throw new InvalidOperationException("self-test 4 failed (non-matching primary preserved in plan & rollback)");

        // 5. Primary absent + enabled legacy -> consolidates to leaf + delete legacy
        var p5=PlanTaskMigration(leaf,null,
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true},
            oldExe,newExe);
        if(!p5.HasWork || p5.RegisterName!=leaf || p5.DeleteName!="AutoStart" || p5.TargetOriginallyExisted ||
           p5.AffectedOriginals.Count!=1 || p5.AffectedOriginals[0].Name!="AutoStart" ||
           !TaskXmlMatchesExe(p5.RegisterXml,newExe) || !ParseEnabledFlag(null,p5.RegisterXml))
            throw new InvalidOperationException("self-test 5 failed (legacy-only consolidation)");

        // 6. Neither matches oldExe -> no-op
        var p6=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(otherExe,true),Enabled=true},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(otherExe,true),Enabled=true},
            oldExe,newExe);
        if(p6.HasWork)throw new InvalidOperationException("self-test 6 failed (no-op)");

        // 7. Primary already points to newExe (disabled) + enabled legacy matching oldExe -> enables primary + deletes legacy
        var p7=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(newExe,false),Enabled=false},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true},
            oldExe,newExe);
        if(!p7.HasWork || p7.RegisterName!=leaf || p7.DeleteName!="AutoStart" || p7.AffectedOriginals.Count!=2 ||
           !TaskXmlMatchesExe(p7.RegisterXml,newExe) || !ParseEnabledFlag(null,p7.RegisterXml))
            throw new InvalidOperationException("self-test 7 failed (new primary + active legacy)");

        // 8. Matching primary + non-matching legacy -> updates ONLY primary; legacy excluded from AffectedOriginals!
        var p8=PlanTaskMigration(leaf,
            new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(oldExe,true),Enabled=true},
            new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(otherExe,true),Enabled=true},
            oldExe,newExe);
        if(!p8.HasWork || p8.RegisterName!=leaf || p8.DeleteName!=null ||
           p8.AffectedOriginals.Count!=1 || p8.AffectedOriginals[0].Name!=leaf)
            throw new InvalidOperationException("self-test 8 failed (non-matching legacy excluded from rollback)");

        string tempDir=Path.Combine(Path.GetTempPath(),"df-selftest-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try{
            // 9. UTF-16LE round-trip for CJK path (without BOM)
            string probeFile=Path.Combine(tempDir,"utf16.txt");
            const string cjkPath=@"D:\游戏工具\双融 DualFusion";
            File.WriteAllText(probeFile,cjkPath,new UnicodeEncoding(false,false));
            byte[] raw=File.ReadAllBytes(probeFile);
            if(raw.Length>=2 && raw[0]==0xFF && raw[1]==0xFE)throw new InvalidOperationException("unexpected UTF-16 BOM");
            if(Encoding.Unicode.GetString(raw)!=cjkPath)throw new InvalidOperationException("UTF-16LE CJK round-trip mismatch");

            // 10. Non-matching primary untouched during BOTH forward migration AND external rollback;
            //     and pre-existing unrelated pending snapshot is preserved!
            string preExistingPending=Path.Combine(tempDir,"older.task-rollback.pending.xml");
            File.WriteAllText(preExistingPending,"<PreExisting/>",Encoding.UTF8);
            string txSnap1=Path.Combine(tempDir,"tx1.task-rollback.pending.xml");
            var store1=new MockTaskFolderStore();
            store1.Tasks[leaf]=new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(otherExe,true),Enabled=true};
            store1.Tasks["AutoStart"]=new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true};
            int rc1=SyncElevatedTaskCore(store1,leaf,oldExe,newExe,txSnap1);
            if(rc1!=20 || !File.Exists(txSnap1))throw new InvalidOperationException("self-test 10a failed");
            if(!TaskXmlMatchesExe(store1.Tasks["AutoStart"].OriginalXml,newExe))throw new InvalidOperationException("self-test 10b failed");
            // Simulate external rollback; primary MUST NEVER appear in MutatedLog!
            int rc1r=RestoreTaskSnapshotCore(store1,txSnap1);
            if(rc1r!=0 || File.Exists(txSnap1) || !File.Exists(preExistingPending))throw new InvalidOperationException("self-test 10c failed");
            if(!TaskXmlMatchesExe(store1.Tasks["AutoStart"].OriginalXml,oldExe))throw new InvalidOperationException("self-test 10d failed");
            if(store1.MutatedLog.Any(m=>m.IndexOf(leaf,StringComparison.OrdinalIgnoreCase)>=0))
                throw new InvalidOperationException("self-test 10e failed (non-matching primary was mutated!)");

            // 10f. No-op migration (unrelated tasks) creates no snapshot and leaves preExistingPending untouched
            string txSnapNoop=Path.Combine(tempDir,"tx-noop.task-rollback.pending.xml");
            var storeNoop=new MockTaskFolderStore();
            storeNoop.Tasks[leaf]=new TaskSnapshotItem{Name=leaf,OriginalXml=makeXml(otherExe,true),Enabled=true};
            int rcNoop=SyncElevatedTaskCore(storeNoop,leaf,oldExe,newExe,txSnapNoop);
            if(rcNoop!=0 || File.Exists(txSnapNoop) || !File.Exists(preExistingPending))
                throw new InvalidOperationException("self-test 10f failed (no-op touched snapshot state)");

            // 11. Partial failure + internal compensation failure -> exit 21 + durable snapshot preserved;
            //     retry RestoreTaskSnapshotCore when failure clears -> succeeds and cleans up ONLY txSnap2.
            string txSnap2=Path.Combine(tempDir,"tx2.task-rollback.pending.xml");
            var store2=new MockTaskFolderStore();
            store2.Tasks["AutoStart"]=new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true};
            store2.OnDelete=(n)=>new IOException("injected delete failure");
            int rc2=SyncElevatedTaskCore(store2,leaf,oldExe,newExe,txSnap2);
            if(rc2!=21 || !File.Exists(txSnap2))throw new InvalidOperationException("self-test 11a failed (expected exit 21 + preserved snapshot)");
            // Failing external restore keeps snapshot on disk and returns 32
            int rc2Fail=RestoreTaskSnapshotCore(store2,txSnap2);
            if(rc2Fail!=32 || !File.Exists(txSnap2))throw new InvalidOperationException("self-test 11b failed (failed restore deleted snapshot)");
            // Clearing fault allows external restore to succeed, deleting leaf and restoring AutoStart
            store2.OnDelete=null;
            int rc2Ok=RestoreTaskSnapshotCore(store2,txSnap2);
            if(rc2Ok!=0 || File.Exists(txSnap2) || store2.Tasks.ContainsKey(leaf) || !TaskXmlMatchesExe(store2.Tasks["AutoStart"].OriginalXml,oldExe))
                throw new InvalidOperationException("self-test 11c failed");

            // 11d. Partial failure where internal compensation SUCCEEDS -> deletes txSnap3, keeps preExistingPending, returns 32 (not 21)
            string txSnap3=Path.Combine(tempDir,"tx3.task-rollback.pending.xml");
            var store3=new MockTaskFolderStore();
            store3.Tasks["AutoStart"]=new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true};
            store3.OnDelete=(n)=>string.Equals(n,"AutoStart",StringComparison.OrdinalIgnoreCase)?new IOException("delete legacy fail"):null;
            int rc3=SyncElevatedTaskCore(store3,leaf,oldExe,newExe,txSnap3);
            if(rc3!=32 || File.Exists(txSnap3) || !File.Exists(preExistingPending) ||
               store3.Tasks.ContainsKey(leaf) || !TaskXmlMatchesExe(store3.Tasks["AutoStart"].OriginalXml,oldExe))
                throw new InvalidOperationException("self-test 11d failed (confirmed compensation state mismatch)");

            // 12. Missing required snapshot file MUST fail (32), never return 0!
            int rcMissing=RestoreTaskSnapshotCore(store2,Path.Combine(tempDir,"does-not-exist.xml"));
            if(rcMissing!=32)throw new InvalidOperationException("self-test 12 failed (missing snapshot returned "+rcMissing+")");

            // 13. Non-destructive registry backup & restore preserves child subkeys, unrelated values, absent owned values & exact kinds
            string regSnap=Path.Combine(tempDir,"reg-backup.xml");
            var regStore=new MockUninstallRegStore{Exists=true};
            regStore.ChildSubKeys.Add("CustomChildKey");
            regStore.SetValue("UnrelatedValue","keep-me",RegistryValueKind.ExpandString);
            regStore.SetValue("DisplayVersion","0.5.0",RegistryValueKind.String);
            regStore.SetValue("NoModify",1,RegistryValueKind.DWord);
            // InstallLocation intentionally absent before upgrade
            if(BackupUninstallRegistryCore(regStore,regSnap)!=0)throw new InvalidOperationException("self-test 13a failed");
            // Simulate installer overwriting all 9 owned values
            regStore.SetValue("DisplayVersion","0.6.0",RegistryValueKind.String);
            regStore.SetValue("InstallLocation",@"D:\NewPath",RegistryValueKind.String);
            regStore.SetValue("Publisher","DualFusion",RegistryValueKind.String);
            if(RestoreUninstallRegistryCore(regStore,regSnap)!=0)throw new InvalidOperationException("self-test 13b failed");
            if(!regStore.Exists || !regStore.ChildSubKeys.Contains("CustomChildKey"))
                throw new InvalidOperationException("self-test 13c failed (child subkey lost)");
            if(!regStore.Values.ContainsKey("UnrelatedValue") || (string)regStore.Values["UnrelatedValue"].Value!="keep-me" || regStore.Values["UnrelatedValue"].Kind!=RegistryValueKind.ExpandString)
                throw new InvalidOperationException("self-test 13d failed (unrelated value lost)");
            if(regStore.Values.ContainsKey("InstallLocation") || regStore.Values.ContainsKey("Publisher"))
                throw new InvalidOperationException("self-test 13e failed (absent owned values recreated)");
            if((string)regStore.Values["DisplayVersion"].Value!="0.5.0" || (int)regStore.Values["NoModify"].Value!=1 || regStore.Values["NoModify"].Kind!=RegistryValueKind.DWord)
                throw new InvalidOperationException("self-test 13f failed (present owned values not restored accurately)");

            // 14. Fresh install (key originally absent) rollback deletes only empty key; preserves key if external child subkey appeared
            string regSnapAbsent=Path.Combine(tempDir,"reg-absent.xml");
            var regStore2=new MockUninstallRegStore{Exists=false};
            if(BackupUninstallRegistryCore(regStore2,regSnapAbsent)!=0)throw new InvalidOperationException("self-test 14a failed");
            regStore2.SetValue("DisplayVersion","0.6.0",RegistryValueKind.String);
            if(RestoreUninstallRegistryCore(regStore2,regSnapAbsent)!=0 || regStore2.Exists)
                throw new InvalidOperationException("self-test 14b failed (empty newly created key not removed)");
            regStore2.SetValue("DisplayVersion","0.6.0",RegistryValueKind.String);
            regStore2.ChildSubKeys.Add("ExternalChild");
            if(RestoreUninstallRegistryCore(regStore2,regSnapAbsent)!=0 || !regStore2.Exists || regStore2.Values.ContainsKey("DisplayVersion") || !regStore2.ChildSubKeys.Contains("ExternalChild"))
                throw new InvalidOperationException("self-test 14c failed (external child key deleted on rollback)");

            // 15. Owned value with unsupported RegistryValueKind or null decoded value fails closed during backup (32)
            var regStore3=new MockUninstallRegStore{Exists=true};
            regStore3.SetValue("DisplayName","weird",RegistryValueKind.Unknown);
            if(BackupUninstallRegistryCore(regStore3,Path.Combine(tempDir,"reg-bad.xml"))!=32)
                throw new InvalidOperationException("self-test 15a failed (unsupported owned kind did not fail closed)");
            var regStore3b=new MockUninstallRegStore{Exists=true};
            regStore3b.SetValue("InstallLocation",null,RegistryValueKind.None);
            if(BackupUninstallRegistryCore(regStore3b,Path.Combine(tempDir,"reg-none.xml"))!=32)
                throw new InvalidOperationException("self-test 15b failed (present undecodable REG_NONE value did not fail closed)");

            // 16. Snapshot filename collision with pre-existing pending recovery record MUST fail closed without overwriting or deleting it!
            string collidingSnap=Path.Combine(tempDir,"colliding.task-rollback.pending.xml");
            const string existingPendingContent="<DualFusionTaskRollback targetLeaf=\"Old\" leafExisted=\"1\" />";
            File.WriteAllText(collidingSnap,existingPendingContent,Encoding.UTF8);
            var storeCollide=new MockTaskFolderStore();
            storeCollide.Tasks["AutoStart"]=new TaskSnapshotItem{Name="AutoStart",OriginalXml=makeXml(oldExe,true),Enabled=true};
            int rcCollide=SyncElevatedTaskCore(storeCollide,leaf,oldExe,newExe,collidingSnap);
            if(rcCollide!=32 || storeCollide.MutatedLog.Count!=0 || !File.Exists(collidingSnap) ||
               File.ReadAllText(collidingSnap,Encoding.UTF8)!=existingPendingContent)
                throw new InvalidOperationException("self-test 16 failed (snapshot collision overwrote or deleted pre-existing record)");

            // 17. Malformed / incomplete registry & task snapshots fail closed (32) with ZERO store mutations!
            string badRegSnap=Path.Combine(tempDir,"bad-reg.xml");
            File.WriteAllText(badRegSnap,"<DualFusionRegBackup existed=\"1\"><Value name=\"DisplayName\" present=\"1\" kind=\"String\">x</Value></DualFusionRegBackup>",Encoding.UTF8);
            var regStore4=new MockUninstallRegStore{Exists=true};
            regStore4.SetValue("DisplayVersion","keep",RegistryValueKind.String);
            if(RestoreUninstallRegistryCore(regStore4,badRegSnap)!=32 || (string)regStore4.Values["DisplayVersion"].Value!="keep")
                throw new InvalidOperationException("self-test 17a failed (incomplete registry snapshot mutated store)");

            string badTaskSnap=Path.Combine(tempDir,"bad-task.xml");
            File.WriteAllText(badTaskSnap,"<DualFusionTaskRollback targetLeaf=\"AutoStart\" leafExisted=\"1\"></DualFusionTaskRollback>",Encoding.UTF8);
            var storeBadTask=new MockTaskFolderStore();
            if(RestoreTaskSnapshotCore(storeBadTask,badTaskSnap)!=32 || storeBadTask.MutatedLog.Count!=0)
                throw new InvalidOperationException("self-test 17b failed (incomplete task snapshot mutated store)");
        }finally{
            try{Directory.Delete(tempDir,recursive:true);}catch{}
        }

        return 0;
    }
    static bool AllowVersion(Version current,Version next,string dll){return current<=next;}
    [MTAThread] static int Main(string[] args){
        try{
            switch(args[0]){
                case "self-test":return RunSelfTest();
                case "read-reg":return ReadRegisteredInstallLocation(args.Length>1?args[1]:null);
                case "backup-reg":return BackupUninstallRegistry(args.Length>1?args[1]:null);
                case "restore-reg":return RestoreUninstallRegistry(args.Length>1?args[1]:null);
                case "level":{
                    string prevDir=args.Length>1?args[1]:"";
                    string targetDir=args.Length>2?args[2]:"";
                    return CheckLevel(CollectAppPaths(args,1),prevDir,targetDir);
                }
                case "check-paths":{
                    if(args.Length<2)return 87;
                    return CheckPaths(args[1],args.Length>2?args[2]:"",args.Length>3?args[3]:"");
                }
                case "verify-prev":{
                    if(args.Length<3)return 87;
                    return VerifyPrevCleanup(args[1],args[2]);
                }
                case "verify":
                    Verify(0);Verify(1);
                    return (Installed(Names[0])?0:1)|(Installed(Names[1])?0:2);
                case "prepare":{
                    var appPaths=CollectAppPaths(args,2);
                    foreach(var appExe in appPaths){
                        if(File.Exists(appExe)){
                            var installed=FileVersionInfo.GetVersionInfo(appExe);
                            if(!AllowVersion(Order(installed.ProductVersion),Order(args[1]),Path.ChangeExtension(appExe,"dll"))){
                                Log("Refusing downgrade at "+appExe);return 1638;
                            }
                        }
                    }
                    Log("Starting "+args[1]+" targets="+string.Join(" | ",appPaths));
                    int result=Dependencies();
                    if(result!=0)return 1603;
                    return Prepare(appPaths);
                }
                case "launch":{
                    string targetExe=(args.Length>3?AppExeFromDir(args[3]):null)??DefaultApp;
                    return Start(targetExe,args[1]=="11",args[2]);
                }
                case "sync-task":{
                    if(args.Length<4)return 87;
                    return SyncElevatedTask(args[1],args[2],args[3],args.Length>4?args[4]:null);
                }
                case "restore-task":{
                    if(args.Length<2)return 87;
                    return RestoreTaskSnapshot(args[1]);
                }
                case "error":{
                    string resultCode=args.Length>1?args[1]:"";
                    string step=args.Length>2?args[2]:"";
                    string errRaw=args.Length>3?args[3]:"";
                    string attempts=args.Length>4?args[4]:"";
                    if(string.IsNullOrEmpty(step)){
                        Log("Setup failed "+resultCode);
                    }else{
                        string win32Detail=errRaw;
                        int errNum;
                        if(int.TryParse(errRaw,out errNum) && errNum!=0){
                            try{win32Detail=errNum+" ("+new System.ComponentModel.Win32Exception(errNum).Message+")";}
                            catch{}
                        }
                        Log("Setup failed result="+resultCode+" step="+step+" win32="+win32Detail+
                            (string.IsNullOrEmpty(attempts) || attempts=="0"?"":" attempts="+attempts));
                    }
                    return 0;
                }
                default:return 87;
            }
        }catch(Exception e){
            try{Log(e.ToString());}catch{}
            return 1603;
        }
    }
}
