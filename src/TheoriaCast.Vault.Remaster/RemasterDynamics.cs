using System.Runtime.InteropServices;

namespace TheoriaCast.Music.Api;

internal static class RemasterDynamics
{
    private const int Block = 8192;
    private static double Coefficient(int rate,double milliseconds) => Math.Exp(-1000/(rate*milliseconds));
    private static double Linear(double db) => Math.Pow(10,db/20);

    // All channels share the envelope, keeping the stereo image stable.
    internal static double Bus(string input,string output,int rate,int channels,RemasterSettings p,double threshold,CancellationToken ct)
    {
        using var source = File.OpenRead(input);
        using var target = File.Create(output);
        var samples = new float[Block*channels];
        double attack = Coefficient(rate,p.attack_ms!.Value);
        double fastRelease = Coefficient(rate,p.release_ms!.Value*.65);
        double slowRelease = Coefficient(rate,p.release_ms.Value*1.8);
        double max = p.max_gr_db!.Value, ratio = p.ratio!.Value, reduction = 0, highest = 0;
        double drive = p.saturation!.Value;
        while (source.Position<source.Length) {
            ct.ThrowIfCancellationRequested();
            int count = Read(source,samples,channels);
            for (int offset=0;offset<count;offset+=channels) {
                double peak=0;
                for(int ch=0;ch<channels;ch++) peak=Math.Max(peak,Math.Abs(samples[offset+ch]));
                double wanted=Math.Clamp((20*Math.Log10(Math.Max(peak,1e-12))-threshold)*(1-1/ratio),0,max);
                double memory=wanted>reduction ? attack : fastRelease+(slowRelease-fastRelease)*reduction/Math.Max(max,.001);
                reduction=wanted+memory*(reduction-wanted);
                highest=Math.Max(highest,reduction);
                double gain=Linear(-reduction);
                for(int ch=0;ch<channels;ch++){
                    double v=samples[offset+ch]*gain;
                    samples[offset+ch]=(float)(drive==0?v:Math.Tanh(drive*v)/drive);
                }
            }
            target.Write(MemoryMarshal.AsBytes(samples.AsSpan(0,count)));
        }
        return highest;
    }

    // The input is band-limited, 4x oversampled PCM. Look ahead across block boundaries;
    // release can only increase the gain gradually, and the current frame is a hard bound.
    internal static double Limit(string input,string output,int rate,int channels,double gainDb,double ceilingDb,
        double lookaheadMs,double releaseMs,CancellationToken ct)
    {
        using var source=File.OpenRead(input);
        using var target=File.Create(output);
        int ahead=Math.Max(1,(int)Math.Round(rate*lookaheadMs/1000));
        var data=new float[(Block+ahead)*channels];
        var peaks=new double[Block+ahead];
        var queue=new int[peaks.Length];
        double gain=Linear(gainDb),ceiling=Linear(ceilingDb),env=1,min=1;
        double attack=Coefficient(rate,lookaheadMs/5),release=Coefficient(rate,releaseMs);
        int frames=Read(source,data,channels)/channels;
        while(frames>0) {
            ct.ThrowIfCancellationRequested();
            for(int f=0;f<frames;f++){
                double peak=0;
                for(int c=0;c<channels;c++) peak=Math.Max(peak,Math.Abs(data[f*channels+c]));
                peaks[f]=peak*gain;
            }
            int take=Math.Min(Block,frames),head=0,tail=0,next=0;
            for(int f=0;f<take;f++){
                while(head<tail && queue[head]<f)head++;
                while(next<frames && next<=f+ahead) {
                    while(tail>head && peaks[queue[tail-1]]<=peaks[next])tail--;
                    queue[tail++]=next++;
                }
                double wanted=Math.Min(1,ceiling/Math.Max(peaks[queue[head]],1e-12));
                env=wanted+(env-wanted)*(wanted<env?attack:release);
                env=Math.Min(env,ceiling/Math.Max(peaks[f],1e-12));
                min=Math.Min(min,env);
                for(int c=0;c<channels;c++)data[f*channels+c]*=(float)(gain*env);
            }
            target.Write(MemoryMarshal.AsBytes(data.AsSpan(0,take*channels)));
            int carry=(frames-take)*channels;
            Array.Copy(data,take*channels,data,0,carry);
            frames=(carry+Read(source,data.AsSpan(carry),channels))/channels;
        }
        return -20*Math.Log10(min);
    }

    private static int Read(FileStream source,Span<float> samples,int channels)
    {
        Span<byte> bytes=MemoryMarshal.AsBytes(samples);
        int length=(int)Math.Min(bytes.Length,source.Length-source.Position);
        if(length%(4*channels)!=0)throw new InvalidDataException("Incomplete PCM frame.");
        source.ReadExactly(bytes[..length]);
        return length/4;
    }
}
