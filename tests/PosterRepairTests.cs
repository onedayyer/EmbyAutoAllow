using System;using System.IO;using System.Linq;using System.Reflection;using System.Collections.Generic;using System.Net;using System.Net.Http;using System.Text.Json;using System.Threading;using System.Threading.Tasks;
using EmbyAutoAllow;using MediaBrowser.Controller;using MediaBrowser.Controller.Entities;using MediaBrowser.Controller.Entities.Movies;using MediaBrowser.Controller.Library;using MediaBrowser.Common.Configuration;using MediaBrowser.Model.Entities;using MediaBrowser.Model.Serialization;using MediaBrowser.Model.Logging;using MediaBrowser.Model.Providers;
public class Proxy:DispatchProxy {public Func<MethodInfo,object[],object> F;protected override object Invoke(MethodInfo m,object[] a)=>F(m,a);public static T Make<T>(Func<MethodInfo,object[],object> f) where T:class {var p=Create<T,Proxy>();((Proxy)(object)p).F=f;return p;}}
class Handler:HttpMessageHandler {public Action Apply;public int Posts,Searches;public bool Fail;public bool TokenSeen;protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){TokenSeen=r.Headers.Contains("X-Emby-Token");if(r.Method==HttpMethod.Post){Posts++;if(!Fail)Apply?.Invoke();return Task.FromResult(new HttpResponseMessage(Fail?HttpStatusCode.BadRequest:HttpStatusCode.OK){Content=new StringContent("")});}Searches++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"Images\":[{\"ProviderName\":\"MovieDb\",\"Type\":0,\"Url\":\"https://image.tmdb.org/t/p/original/a.jpg\",\"Language\":\"zh\"}]}")});}}
class Tests {
 static int n;static Type M=typeof(Plugin).Assembly.GetType("EmbyAutoAllow.PosterRepairManager");static object Call(object o,string name,params object[] a)=>o.GetType().GetMethod(name,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic).Invoke(o,a);static void Check(bool b,string s){if(!b)throw new Exception(s);n++;Console.WriteLine("PASS "+s);}
 static async Task<PosterRepairReport> Done(object m){for(int i=0;i<400;i++){var r=(PosterRepairReport)Call(m,"Status",0,100);if(r.State!="Scanning"&&r.State!="Executing")return r;await Task.Delay(10);}throw new Exception("task timeout");}
 static async Task Main(){
 var choose=M.GetMethod("Choose",BindingFlags.NonPublic|BindingFlags.Static);
 Func<string,string,RemoteImageInfo> img=(l,u)=>new RemoteImageInfo{Language=l,Url=u,ProviderName="MovieDb",Type=ImageType.Primary};
 var items=new[]{img("en","https://image.tmdb.org/t/p/original/en.jpg"),img(null,"https://image.tmdb.org/t/p/original/plain.jpg"),img("zh-CN","https://image.tmdb.org/t/p/original/zh.jpg")};
 Check(((RemoteImageInfo)choose.Invoke(null,new object[]{items,"en"})).Language=="zh-CN","Chinese preferred over original");
 Check(((RemoteImageInfo)choose.Invoke(null,new object[]{items.Take(2),"en"})).Language=="en","known original preferred over textless");
 Check(((RemoteImageInfo)choose.Invoke(null,new object[]{items.Take(2),null})).Language==null,"unknown original uses textless");
 Check(choose.Invoke(null,new object[]{new[]{img("zh","https://evil.test/a.jpg")},null})==null,"untrusted host rejected");
 foreach(var mode in new[]{"confirmed","unknown","noid","unselected","changed","failure","imagechanged","tmdbchanged","approved","noop"}){
 var root=Path.Combine(Path.GetTempPath(),"poster-test-"+Guid.NewGuid());Directory.CreateDirectory(root);var path=Path.Combine(root,"poster.jpg");var screenshot=Path.Combine(root,"screenshot.jpg");File.WriteAllText(path,"old image");File.WriteAllText(screenshot,"old image");
 var cfg=new PluginConfiguration{PosterRepairLibraryIds=mode=="unselected"?"8":"7",EmbyApiKey="test"};
 var movie=new Movie{InternalId=101,Name="movie",ProviderIds=new ProviderIdDictionary{{"Tmdb",mode=="noid"?"":"123"}},ImageInfos=new[]{new ItemImageInfo{Path=path,Type=ImageType.Primary,DateModified=DateTimeOffset.UtcNow},new ItemImageInfo{Path=screenshot,Type=(mode=="unknown"||mode=="approved")?ImageType.Backdrop:ImageType.Screenshot}}};
 var folder=new CollectionFolder{InternalId=7};
 var library=Proxy.Make<ILibraryManager>((m,a)=>m.Name=="GetVirtualFolders"?new List<VirtualFolderInfo>{new VirtualFolderInfo{ItemId="7",Name="Movies"}}:m.Name=="GetInternalItemIds"?new long[]{101}:m.Name=="GetItemList"?new BaseItem[]{movie}:m.Name=="GetCollectionFolders"?new[]{folder}:m.Name=="GetItemById"?movie:null);
 var host=Proxy.Make<IServerApplicationHost>((m,a)=>m.Name=="GetLocalApiUrl"?"http://127.0.0.1:8096/emby":null);
 var paths=Proxy.Make<IApplicationPaths>((m,a)=>root);
 var json=Proxy.Make<IJsonSerializer>((m,a)=>m.Name=="SerializeToString"?JsonSerializer.Serialize(a[0],a[0].GetType()):m.Name=="DeserializeFromString"?JsonSerializer.Deserialize((string)a[0],m.GetGenericArguments()[0]):m.Name=="DeserializeFromFile"?JsonSerializer.Deserialize(File.ReadAllText((string)a[0]),m.GetGenericArguments()[0]):null);
 var log=Proxy.Make<ILogger>((m,a)=>null);var h=new Handler{Fail=mode=="failure",Apply=()=>{if(mode!="noop")File.WriteAllText(path,"official poster");}};var manager=Activator.CreateInstance(M,BindingFlags.Instance|BindingFlags.NonPublic,null,new object[]{library,host,paths,json,log,new SemaphoreSlim(1,1),(Func<bool>)(()=>false),(Func<PluginConfiguration>)(()=>cfg),new HttpClient(h)},null);
 Call(manager,"Scan");var r=await Done(manager);
 if(mode=="noid"||mode=="unselected"){Check(r.Rows.Count==0&&h.Searches==0,mode+" never searched or changed");}
 else {
 Check(r.Rows.Count==1,"preview recorded "+mode);
 if(mode=="unknown"||mode=="approved"){Check(!r.Rows[0].Confirmed&&h.Searches==0,"backdrop equality alone is not screenshot evidence");try{Call(manager,"Execute",r.ScanId,new long[]{101},Array.Empty<long>());throw new Exception("expected reject");}catch(TargetInvocationException){Check(h.Posts==0,"uncertain image requires explicit confirmation");}if(mode=="approved"){Call(manager,"Execute",r.ScanId,new long[]{101},new long[]{101});r=await Done(manager);Check(h.Posts==1&&r.Rows[0].Status=="Repaired","explicit screenshot approval permits one replacement");}}
 else {Check(r.Rows[0].Confirmed&&r.Rows[0].PosterUrl!=null,"screenshot hash evidence and TMDB search "+mode);if(mode=="changed")cfg.PosterRepairLibraryIds="8";if(mode=="tmdbchanged")movie.ProviderIds["Tmdb"]="234";if(mode=="imagechanged")File.WriteAllText(path,"new manual image");
 Call(manager,"Execute",r.ScanId,new long[]{101},Array.Empty<long>());r=await Done(manager);
 if(mode=="changed"||mode=="tmdbchanged"||mode=="imagechanged")Check(h.Posts==0&&r.Rows[0].Status=="Skipped","deselected library rechecked immediately before apply");
 else {Check(h.Posts==1&&h.TokenSeen,"one authenticated Primary-only request "+mode);Check(File.ReadAllText(r.Rows[0].BackupPath)=="old image","original backed up before replace "+mode);Check(r.Rows[0].Status==((mode=="failure"||mode=="noop")?"Uncertain":"Repaired"),"result recorded "+mode);Check(File.ReadAllText(path)==((mode=="failure"||mode=="noop")?"old image":"official poster"),"saved Primary verified after response "+mode);}
 }
 }
 ((IDisposable)manager).Dispose();
 }
 Console.WriteLine("Passed "+n+" poster checks.");
 }
}
