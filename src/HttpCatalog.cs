using System.Globalization;
using System.Speech.Synthesis;
using System.Text.Json;

internal static class HttpCatalog
{
    internal static byte[] Read(string path,Settings current,Preferences prefs) =>
        Build(path,current,prefs,Preferences.Engines,Preferences.Available,Revision,WindowsVoices);

    internal static string[] WindowsVoices()
    {
        using var speech=new SpeechSynthesizer();
        return speech.GetInstalledVoices().Where(v=>v.Enabled && v.VoiceInfo.Culture.Name=="ko-KR")
            .Select(v=>v.VoiceInfo.Name).ToArray();
    }

    static string? Revision(string engine)=>Preferences.Edition=="Download"
        ? Preferences.InstalledModel(engine,Preferences.ModelRoot(engine))?.Info.Revision : null;

    // A catalog describes selections. No model loading, credentials or provider calls.
    static byte[] Build(string path,Settings current,Preferences prefs,string[] engines,
        Func<string,bool> available,Func<string,string?> revision,Func<string[]> windows)
    {
        var items=new List<object>();
        string[] local=current.CloudOnly ? [] : engines;
        var cloud=prefs.Eleven;
        var ai=prefs.OpenAi;
        switch (path)
        {
            case "/api/engines":
                foreach (var id in local)
                {
                    var spec=EngineSpec.For(id);
                    items.Add(new { id,label=spec.Label,selected=id==current.Name,
                        available=id=="windows" ? (bool?)null : available(id),
                        minSpeed=spec.MinSpeed,maxSpeed=spec.MaxSpeed });
                }
                items.Add(new { id="elevenlabs",label="ElevenLabs",selected=false,
                    available=cloud.Ready,minSpeed=0.7m,maxSpeed=1.2m });
                if (ai.HasAccess)
                    items.Add(new { id="openai",label="OpenAI Realtime",selected=false,available=true,minSpeed=0.7m,maxSpeed=1.2m });
                break;
            case "/api/models":
                foreach (var engine in local)
                    if (EngineSpec.For(engine).RequiresModel && available(engine))
                        items.Add(new { engine,id=engine,revision=revision(engine),selected=current.Name==engine });
                foreach (var pair in cloud.Pairs().Select(p=>p.Model).Distinct().Where(id=>id!=cloud.ModelId))
                    items.Add(new { engine="elevenlabs",id=pair,revision=(string?)null,selected=false });
                if (ai.HasAccess)
                    foreach (var pair in ai.Pairs().Select(p=>p.Model).Distinct().Where(id=>id!=ai.ModelId))
                        items.Add(new { engine="openai",id=pair,revision=(string?)null,selected=false });
                if (ElevenOptions.ValidId(cloud.ModelId))
                    items.Add(new { engine="elevenlabs",id=cloud.ModelId,revision=(string?)null,selected=true });
                if (ai.HasAccess)
                    items.Add(new { engine="openai",id=ai.ModelId,revision=(string?)null,selected=true });
                break;
            case "/api/voices":
                bool windowsError=false;
                foreach (var engine in local)
                {
                    if (!available(engine)) continue;
                    string[] names;
                    if (engine=="windows")
                    {
                        try { names=windows(); }
                        catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or
                            System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or
                            System.ComponentModel.Win32Exception or ArgumentException)
                        { windowsError=true; continue; }
                    }
                    else names=Enumerable.Range(1,EngineSpec.For(engine).VoiceCount!.Value)
                        .Select(n=>$"화자 {n}").ToArray();
                    for (int i=0;i<names.Length;i++)
                        items.Add(new { engine,id=i.ToString(CultureInfo.InvariantCulture),label=names[i],
                            selected=engine==current.Name && i==current.Speaker });
                }
                void AddVoices(string engine,ElevenOptions options)
                {
                    foreach (var group in options.Pairs().GroupBy(p=>p.Voice))
                        items.Add(new { engine,id=group.Key,label=group.Key,selected=group.Key==options.VoiceId,
                            models=group.Select(p=>p.Model).ToArray() });
                }
                AddVoices("elevenlabs",cloud);
                if (!cloud.Ready && ElevenOptions.ValidId(cloud.VoiceId))
                    items.Add(new { engine="elevenlabs",id=cloud.VoiceId,label=cloud.VoiceId,selected=true,models=Array.Empty<string>() });
                if (ai.HasAccess) AddVoices("openai",ai);
                return JsonSerializer.SerializeToUtf8Bytes(new { items,windowsError });
            default: throw new ArgumentException("지원하지 않는 조회 경로입니다.");
        }
        return JsonSerializer.SerializeToUtf8Bytes(new { items });
    }

    public static void Tests()
    {
        static void Check(bool ok) { if (!ok) throw new Exception("HTTP catalog mismatch"); }
        int calls=0;
        bool fail=false;
        string[] Windows()
        {
            calls++;
            if (fail) throw new InvalidOperationException("fixture");
            return ["voice A","voice B"];
        }
        var prefs=new Preferences { Eleven=new() { ModelId="mock_model",VoiceId="mock_voice" } };
        JsonElement Get(string path,string current="windows") => JsonSerializer.Deserialize<JsonElement>(
            Build("/api/"+path,new(current,1,1),prefs,["windows","ppaso","supertonic"],
                id=>id!="ppaso",_=>null,Windows));
        var engines=Get("engines").GetProperty("items");
        Check(engines.GetArrayLength()==4 && !engines[1].GetProperty("available").GetBoolean());
        var models=Get("models").GetProperty("items");
        Check(models.GetArrayLength()==2 && models[1].GetProperty("id").ValueEquals("mock_model") && calls==0);
        var voices=Get("voices").GetProperty("items");
        Check(voices.GetArrayLength()==13 && voices[1].GetProperty("selected").GetBoolean() && calls==1);
        fail=true;
        Check(Get("voices").GetProperty("windowsError").GetBoolean());
        foreach (string path in new[]{"engines","models","voices"})
            Check(Get(path,Preferences.CloudEngine).GetProperty("items").GetArrayLength()==1);
        Check(calls==2);
        Console.WriteLine("PASS HTTP catalog selection, missing model, Windows voice failure and cloud-only isolation");
    }
}
