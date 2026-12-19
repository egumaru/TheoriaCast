using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TheoriaCast.Music;
using TheoriaCast.Music.Api;
using TheoriaCast.Music.Mcp;

internal static class AutomationChecks
{
    internal static async Task Check(MusicStore store, string take)
    {
        static void Assert(bool ok, string label) { if (!ok) throw new Exception("Automation: "+label); }
        var tools = new MusicTools(store);
        JsonObject Call(MixProjectCommand input) => JsonSerializer.SerializeToNode(tools.MixProjects(input))!.AsObject();
        ProjectLane lane = new("music",take);
        foreach (var bad in new MixCurve[][] {
            [new("mixer","gain_db",[new(-1,0)])], [new("mixer","pan",[new(0,2)])],
            [new("mixer","gain_db",[new(0,0),new(0,1)])], [new("gone","pan",[new(0,0)])],
            [new("mixer","pan",[new(0,0)],"spline")], [new("mixer","pan",[])],
            [new("mixer","pan",[new(0,0)]),new("mixer","pan",[new(1,1)])]
        }) {
            try { Call(new("create",manifest:new("invalid",[lane with {automation=bad}]))); throw new Exception("Invalid curve accepted."); }
            catch (ArgumentException) {}
        }
        var source = Environment.GetEnvironmentVariable("THEORIA_AUTOMATION_WAV");
        bool real = !string.IsNullOrEmpty(source);
        if (real)
        {
            var chunks=new List<string>();
            foreach(var bytes in File.ReadAllBytes(source!).Chunk(256*1024))
                chunks.Add((await store.StageAudio(new(bytes),default)).sha256);
            lane = lane with {take=(await store.ImportRecording(new("automation fixture",chunks.ToArray()),default)).track};
        }
        var project = Call(new("create",manifest:new("Automation",[lane])));
        string id = (string)project["project"]!, head = (string)project["head"]!;
        async Task<byte[]> Render(ProjectLane input)
        {
            string schema = input.clips is null ? "theoriacast.static-mix/v1" : "theoriacast.timeline-mix/v2";
            head=(string)Call(new("render",id,head,new("Automation",[input],schema:schema)))["head"]!;
            await store.RunExport(default);
            var job=store.GetExport(head);
            Assert(job.state=="done",job.error??"render");
            return File.ReadAllBytes(store.GetTrack(head).file_path);
        }
        byte[] plain = await Render(lane);
        byte[] unshaped = await Render(lane with {automation=[]});
        Assert(plain.SequenceEqual(unshaped),"empty curve changed PCM");
        if (!real)
        {
            var clipped = lane with {clips=[new("slice",new(take),start_sample:1,in_sample:1)]};
            var processed = clipped with {dsp=[new("pad","gain_pan",new() { ["gain_db"]=-3 })]};
            foreach (var legacy in new[]{clipped,processed})
            {
                byte[] previous = await Render(legacy);
                byte[] unchanged = await Render(legacy with {automation=[]});
                Assert(previous.SequenceEqual(unchanged),"legacy clip/DSP PCM changed");
            }
            var shifted = await Render(lane with {start_sample=1,automation=[
                new("mixer","gain_db",[new(1,0),new(3,-12)]),
                new("mixer","pan",[new(0,-1),new(2,1)],"step")]});
            static int At(byte[] data,int frame,int side)
            {
                int i=44+frame*6+side*3;
                return (data[i]<<8|data[i+1]<<16|data[i+2]<<24)>>8;
            }
            Assert(At(shifted,1,0)==4096*256 && At(shifted,1,1)==0 && At(shifted,2,0)==0 &&
                At(shifted,2,1)==Math.Round(-8192*256*Math.Pow(10,-6d/20)), "absolute stereo positions");
            var gap = await Render(lane with {
                clips=[new("first",new(take)),new("next",new(take),start_sample:4097)],
                automation=[new("mixer","gain_db",[new(0,0),new(4097,-6)],"step")]});
            Assert(At(gap,0,0)==4096*256 && At(gap,4096,0)==0 &&
                At(gap,4097,0)==Math.Round(4096*256*Math.Pow(10,-6d/20)), "automation clock through silent gap");
        }
        long n = real ? 48000 : 1;
        var shaped = lane with {dsp=[new("pad","gain_pan",[])],automation=[
            new("mixer","gain_db",[new(0,-120),new(n,0)]),
            new("pad","gain_db",[new(n,0),new(n*2,-12),new(n*4,-12),new(n*5,0)])]};
        byte[] mixed = await Render(shaped);
        string render=head;
        var revision=Call(new("get",id))["revision"]!;
        Assert(revision["changes"]!["updated_tracks"]![0]!["automation"]!.AsArray().Count==2,"curve changes missing");
        Assert(!mixed.SequenceEqual(plain),"no fade");
        if (real)
        {
            static double Power(byte[] audio,int second)
            {
                double sum=0;
                for(int at=44+second*48000*6;at<44+(second+1)*48000*6;at+=3)
                {
                    double sample=(audio[at]<<8|audio[at+1]<<16|audio[at+2]<<24)>>8;
                    sum+=sample*sample;
                }
                return sum;
            }
            double delta=10*Math.Log10(Power(mixed,3)/Power(plain,3));
            Assert(Math.Abs(delta+12)<.01 && Power(mixed,0)<Power(plain,0) && Power(mixed,6)==Power(plain,6),"real duck");
            Console.WriteLine($"PASS real fade/duck {delta:F4} dB, hash {Convert.ToHexString(SHA256.HashData(mixed))}");
        }
        await Render(lane);
        var restored=Call(new("rollback",id,head,revision:render));
        Assert(JsonNode.DeepEquals(restored["revision"]!["manifest"],revision["manifest"]),"rollback");
        string jobId=(string)Call(new("regenerate",id,revision:render))["job"]!;
        await store.RunExport(default);
        var regenerated=tools.ExportJob(jobId);
        Assert(regenerated.state=="done" &&
            (string?)regenerated.recipe?["verification"]?["wav_sha256"]==Convert.ToHexStringLower(SHA256.HashData(mixed)),
            "MCP regeneration receipt");
        using var audioAgain = store.OpenTrackAudio(render,default);
        Assert(SHA256.HashData(audioAgain).SequenceEqual(SHA256.HashData(mixed)),"regeneration changed audio");
        Console.WriteLine("PASS automation: validation, MCP, changes, rollback, WAV regeneration");
    }
}
