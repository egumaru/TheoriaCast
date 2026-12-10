using System.IO.Compression;

namespace TheoriaCast.Music.Api;

public sealed partial class MusicStore
{
    internal async Task<Stream> RemasterAudio(string id,CancellationToken ct)
    {
        var job=GetExport(id);
        if(job.request.kind!="remaster" || job.state!="done" || (string?)job.recipe?["verification"]?["status"]!="verified")
            throw new InvalidOperationException("検証済みのリマスタがありません。");
        using var archive=ZipFile.OpenRead(Path.Combine(ExportDirectory,id+".zip"));
        var item=archive.GetEntry("remastered.wav")??throw new InvalidDataException("WAV is missing.");
        var audio=ScratchStream();
        try{
            using var entry=item.Open();
            await entry.CopyToAsync(audio,ct);
            audio.Position=0;
            if(HashAudio(audio)!=(string?)job.recipe["output_sha256"])throw new InvalidDataException("WAV hash mismatch.");
            return audio;
        }catch{audio.Dispose();throw;}
    }
}
