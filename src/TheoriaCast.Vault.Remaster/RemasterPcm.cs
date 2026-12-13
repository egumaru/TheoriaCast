using System.Text;

namespace TheoriaCast.Music.Api;

internal sealed record RemasterPcm(int rate,int channels,int bits,string codec,long frames)
{
    internal static RemasterPcm Read(string path)
    {
        using var file=File.OpenRead(path);
        using var reader=new BinaryReader(file);
        string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
        if(Tag()!="RIFF")throw new InvalidDataException("RIFF PCM WAV is required.");
        reader.ReadUInt32();
        if(Tag()!="WAVE")throw new InvalidDataException("Missing WAVE signature.");
        int rate=0,channels=0,bits=0,align=0;
        string? codec=null;
        long length=-1;
        while(file.Position+8<=file.Length){
            string chunk=Tag();
            long size=reader.ReadUInt32(), start=file.Position;
            if(size>file.Length-start)throw new InvalidDataException("Truncated WAV chunk.");
            if(chunk=="fmt "){
                if(size<16)throw new InvalidDataException("Invalid PCM format.");
                int type=reader.ReadUInt16();
                channels=reader.ReadUInt16();rate=reader.ReadInt32();reader.ReadUInt32();
                align=reader.ReadUInt16();bits=reader.ReadUInt16();
                if(type==65534){
                    if(size<40 || reader.ReadUInt16()<22 || reader.ReadUInt16()!=bits)
                        throw new InvalidDataException("Unsupported extensible PCM precision.");
                    uint mask=reader.ReadUInt32();
                    if(mask!=0 && mask!=(channels==1?4u:3u))throw new InvalidDataException("Unsupported channel layout.");
                    var guid=new Guid(reader.ReadBytes(16));
                    type=guid.ToString() switch {"00000001-0000-0010-8000-00aa00389b71"=>1,
                        "00000003-0000-0010-8000-00aa00389b71"=>3,_=>0};
                }
                codec=(type,bits) switch {(1,8)=>"pcm_u8",(1,16)=>"pcm_s16le",(1,24)=>"pcm_s24le",
                    (1,32)=>"pcm_s32le",(3,32)=>"pcm_f32le",(3,64)=>"pcm_f64le",
                    _=>throw new InvalidDataException("Uncompressed integer or floating-point PCM is required.")};
            }
            if(chunk=="data")length=size;
            file.Position=start+size+(size&1);
        }
        if(codec==null || channels is <1 or >2 || rate is <8000 or >192000 || align!=channels*bits/8
            || length<=0 || length%align!=0)throw new InvalidDataException("A complete mono or stereo PCM master is required.");
        return new(rate,channels,bits,codec,length/align);
    }
}
