using System.Runtime.InteropServices;

namespace TheoriaCast.Vault;

public sealed class PlaceholderUnavailableException : IOException;
public sealed record LocalFile(string Path,Location Location,bool Placeholder);

public sealed partial class Storage
{
    // Read the actual spelling and the reparse tag without following the link.
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct FindData
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint High, Low, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=14)] public string Alternate;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr FindFirstFileW(string path,out FindData data);
    [DllImport("kernel32.dll")]
    static extern bool FindClose(IntPtr handle);

    static (string Name,bool Cloud) Inspect(string path)
    {
        var attributes=File.GetAttributes(path);
        if(!OperatingSystem.IsWindows())
        {
            if(attributes.HasFlag(FileAttributes.ReparsePoint))throw new UnauthorizedAccessException();
            return (Path.GetFileName(path),false);
        }
        var handle=FindFirstFileW(path,out var data);
        if(handle==new IntPtr(-1))throw new IOException();
        FindClose(handle);
        // IO_REPARSE_TAG_CLOUD and its numbered variants only. Never follow junctions or symlinks.
        bool cloud=(data.Tag & 0xffff0fff)==0x9000001a;
        if(data.Attributes.HasFlag(FileAttributes.ReparsePoint) && !cloud)throw new UnauthorizedAccessException();
        // Offline and recall-on-access entries may require a download even without a reparse tag.
        const FileAttributes recall=(FileAttributes)(0x00040000|0x00400000);
        return (data.Name,cloud || (data.Attributes & (FileAttributes.Offline|recall))!=0);
    }

    string Root(string mount)
    {
        if(!roots.TryGetValue(mount,out var configured) || !Path.IsPathFullyQualified(configured)) throw new IOException();
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
    }
    public void CheckMount(string mount)
    {
        var path=Root(mount);
        if(!File.GetAttributes(path).HasFlag(FileAttributes.Directory))throw new IOException();
        if(Path.GetPathRoot(path)!=path) Inspect(path);
        using var it=Directory.EnumerateFileSystemEntries(path).GetEnumerator();
        it.MoveNext();
    }

    public LocalFile Local(Location loc,bool metadataOnly=false)
    {
        Validate(loc);
        if(loc.Store!="local")throw new ArgumentException();
        var root=Root(loc.Mount);
        var path=root;
        bool cloud=Path.GetPathRoot(root)!=root && Inspect(root).Cloud;
        foreach(var part in loc.Key.Split('/'))
        {
            if(metadataOnly && cloud)throw new PlaceholderUnavailableException();
            try
            {
                var info=Inspect(Path.Combine(path,part));
                path=Path.Combine(path,info.Name);
                cloud|=info.Cloud;
            }
            catch(IOException) when(cloud) {throw new PlaceholderUnavailableException();}
        }
        return new(path,loc with { Key=Path.GetRelativePath(root,path).Replace('\\','/') },cloud);
    }
    public Location Canonical(Location loc)=>loc.Store=="local"?Local(loc).Location:loc;
}
