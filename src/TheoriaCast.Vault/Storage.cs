using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TheoriaCast.Vault;

public sealed record Retrieval(Location Location, string Via, string? Base64);

public sealed partial class Storage(IReadOnlyDictionary<string,string> roots, Func<string,string?> token,
    HttpMessageHandler? transport = null,TimeSpan? timeoutInterval=null) : IDisposable
{
    const int InlineLimit=65536;
    readonly HttpClient client = new(transport ?? new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false });

    public static void Validate(Location loc)
    {
        static bool Clean(string s) => s.Length is >0 and <=1024 && !s.Any(char.IsControl)
            && s.Split('/').All(p=>p.Length>0 && p is not "." and not ".." && !p.EndsWith('.') && !p.EndsWith(' ')
                && !Regex.IsMatch(p.Split('.')[0].TrimEnd(),@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\z",
                    RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)
                && p.IndexOfAny(['\\',':','?','*','|','"','<','>'])<0);
        if (loc.Store=="local" && Clean(loc.Key) && Regex.IsMatch(loc.Mount,@"\A[\w-]{1,64}\z")
            && (loc.Member=="" || (loc.Key.EndsWith(".zip",StringComparison.OrdinalIgnoreCase) && Clean(loc.Member)))) return;
        if (loc.Store is "gdrive" or "onedrive" && loc.Member=="" && loc.Mount==""
            && Regex.IsMatch(loc.Key,@"\A[a-zA-Z0-9_!-]{1,256}\z")) return;
        throw new ArgumentException("Invalid location.");
    }
    async Task<HttpResponseMessage> Download(Location loc,CancellationToken ct)
    {
        var auth=token(loc.Store);
        if(string.IsNullOrWhiteSpace(auth)) throw new UnauthorizedAccessException();
        var url=loc.Store=="gdrive"
            ? $"https://www.googleapis.com/drive/v3/files/{loc.Key}?alt=media&supportsAllDrives=true"
            : $"https://graph.microsoft.com/v1.0/me/drive/items/{loc.Key}/content";
        using var req=new HttpRequestMessage(HttpMethod.Get,url);
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",auth);
        var response=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
        if(loc.Store=="onedrive" && response.StatusCode==System.Net.HttpStatusCode.Found)
        {
            using var redirect=response;
            var uri=redirect.Headers.Location;
            if (uri is not { IsAbsoluteUri:true, Scheme:"https", IsDefaultPort:true, UserInfo:"" }
                || !(uri.IdnHost.EndsWith(".1drv.com",StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.EndsWith(".sharepoint.com",StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.EndsWith(".files.live.com",StringComparison.OrdinalIgnoreCase)))
                throw new IOException();
            // Never forward Graph authorization to a preauthenticated download URL.
            response=await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
        }
        if(response.StatusCode==System.Net.HttpStatusCode.OK) return response;
        response.Dispose();
        throw new IOException();
    }

    async Task<T> Read<T>(Location loc,Func<Stream,Task<T>> consume,CancellationToken ct)
    {
        Validate(loc);
        if (loc.Store=="local")
        {
            var resolved=Local(loc);
            try
            {
                using var file=File.OpenRead(resolved.Path);
                if(loc.Member=="")return await consume(file);
                using var archive=new ZipArchive(file,ZipArchiveMode.Read);
                using var entry=(archive.GetEntry(loc.Member)??throw new IOException()).Open();
                return await consume(entry);
            }
            catch(IOException) when(resolved.Placeholder) {throw new PlaceholderUnavailableException();}
        }
        using var response=await Download(loc,ct);
        using var body=await response.Content.ReadAsStreamAsync(ct);
        return await consume(body);
    }

    public static async Task<Fingerprint> Hash(Stream stream, CancellationToken ct,MemoryStream? inline=null,int limit=InlineLimit)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[65536];
        long size=0;
        int n;
        while((n=await stream.ReadAsync(buffer,ct))>0)
        {
            size+=n;
            if(inline!=null && size>limit) throw new IOException();
            hash.AppendData(buffer,0,n);
            inline?.Write(buffer,0,n);
        }
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()),size);
    }
    public async Task<Fingerprint> Measure(Location loc,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutInterval??TimeSpan.FromSeconds(45));
        return await Read(loc,s=>Hash(s,timeout.Token),timeout.Token);
    }
    public async Task<Retrieval?> Resolve(IEnumerable<Location> locations,Record asset,bool content,CancellationToken ct)
    {
        Retrieval? unavailable=null;
        foreach(var loc in locations)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutInterval??TimeSpan.FromSeconds(45));
            using var bytes=content && asset.Bytes<=InlineLimit ? new MemoryStream() : null;
            try
            {
                var fp=await Read(loc,s=>Hash(s,timeout.Token,bytes),timeout.Token);
                if(fp.Sha256==asset.Sha256 && fp.Bytes==asset.Bytes)
                    return new(loc,loc.Member!=""?"zip-entry":loc.Store=="local"?"read-file":"provider-download",
                        bytes==null?null:Convert.ToBase64String(bytes.ToArray()));
            }
            catch(PlaceholderUnavailableException) {unavailable??=new(loc,"placeholder",null);}
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException
                or HttpRequestException or OperationCanceledException or ArgumentException or FormatException)
            { ct.ThrowIfCancellationRequested(); }
        }
        return unavailable;
    }
    public void Dispose() => client.Dispose();
}
