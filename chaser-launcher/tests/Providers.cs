using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Chaser
{
    internal static partial class Checks
    {
        static string SampleJson()
        {
            var copy=new {en="Test",ru="Тест"};
            var hash=new string('A',64);
            return new JavaScriptSerializer().Serialize(new {
                schema=1,revision=1,searchHost="catalog.example.org",route="mods",queryKey="q",githubTopic="demo",
                browserHosts=new[]{"links.example.org"},blockedFiles=new[]{"Unsupported.dll"},loader="Loader.dll",
                companions=new[]{"Extra.asi"},rules=new[]{
                    new {contains="proxy-test",notice="modProxy"},new {contains="script-test",notice="modScript"},
                    new {contains="extra-test",notice="modHook"}},
                guidance=new {modHook=copy,modScript=copy},
                recipes=new[]{"Lens.asi","Demo.asi","Loader.dll"}.Select(file=>new {
                    repo="example/"+Path.GetFileNameWithoutExtension(file),tag="v1",file,asset=file,size=1,
                    sha256=hash,pluginHash=hash,description=copy,needs=file=="Loader.dll"?new string[0]:new[]{"Loader.dll"}
                }).ToArray()
            });
        }
        internal static ProviderCatalog SampleCatalog()=>ProviderCatalog.Parse(SampleJson());
        static void ProviderTests()
        {
            string json=SampleJson();
            var sample=SampleCatalog();
            Check(sample.Accepts("links.example.org") && !sample.Accepts("links.example.org.test"),"exact catalogue domains");
            Check(sample.Blocked("unsupported.DLL") && sample.Companion("extra.asi"),"plugin guard declarations");
            Check(sample.Notice("/proxy-test")=="modProxy" && sample.Notice("/script-test")=="modScript" &&
                sample.Notice("/extra-test")=="modHook","declarative dependency advice");
            foreach(string invalid in new[]{json.Insert(1,"\"script\":\"invalid\","),json.Replace("catalog.example.org","localhost"),json.Replace("catalog.example.org","host.example/path"),
                json.Replace("Lens.asi","../Lens.asi"),json.Replace("Demo.asi","Lens.asi"),json.Replace("Lens.asi","version.dll"),
                json.Replace("[\"Loader.dll\"]","[\"Unknown.dll\"]"),json.Replace("[\"Loader.dll\"]","[\"Demo.asi\"]"),
                json.Replace("\"route\":\"mods\"","\"route\":\".*\""),json.Replace("\"schema\":1","\"schema\":2")})
                Reject(()=>ProviderCatalog.Parse(invalid),"catalogInvalid");
            string folder=Path.Combine(Output,Files.Id());
            Directory.CreateDirectory(folder);
            var baseline=ProviderCatalog.LoadFrom(folder);
            string file=Path.Combine(folder,ProviderCatalog.FileName);
            File.WriteAllText(file,json);
            Check(ProviderCatalog.LoadFrom(folder).Recovered,"unsigned file rejected");
            if(baseline.revision==0)return;
            var live=ProviderCatalog.Current;
            Check(!live.Recovered && live.revision==baseline.revision,"signed sidecar and embedded recovery copy");
            string real=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,ProviderCatalog.FileName);
            var data=File.ReadAllBytes(real);
            var signature=File.ReadAllBytes(real+".sig");
            File.WriteAllBytes(file+".sig",signature);
            File.WriteAllBytes(file,data);
            Check(!ProviderCatalog.LoadFrom(folder).Recovered,"valid signature accepted offline");
            data[data.Length-1]^=1;
            File.WriteAllBytes(file,data);
            var fallback=ProviderCatalog.LoadFrom(folder);
            Check(fallback.Recovered && fallback.searchHost==live.searchHost && fallback.Plans.Length==live.Plans.Length,"edited data falls back to signed embedded providers");
            data[data.Length-1]^=1;
            signature[0]^=1;
            File.WriteAllBytes(file,data);
            File.WriteAllBytes(file+".sig",signature);
            Check(ProviderCatalog.LoadFrom(folder).Recovered,"corrupt signature ignored");
            File.WriteAllBytes(file,new byte[131073]);
            Check(ProviderCatalog.LoadFrom(folder).Recovered,"oversize replacement ignored");
        }
    }
}
