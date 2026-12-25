using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

var asm = typeof(Emby.YouTubePlugin.YouTubeChannel).Assembly;
var type = asm.GetType("Emby.YouTubePlugin.YouTubePluginUpdater")!;
const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
var refresh = type.GetMethod("RefreshReleaseAsync", privateStatic)!;
var install = type.GetMethod("InstallAsync", privateStatic, null, new [] {typeof(CancellationToken), typeof(HttpClient)}, null)!;
var lastFailure = type.GetField("_lastFailureUtc", privateStatic)!;
var buildStatus = type.GetMethod("BuildStatus", privateStatic)!;
var buildRestartStatus = type.GetMethod("BuildRestartStatus", privateStatic)!;
Emby.YouTubePlugin.YouTubePluginUpdateStatus Status(string? error = null) =>
    (Emby.YouTubePlugin.YouTubePluginUpdateStatus)buildStatus.Invoke(null, new object?[]{ error })!;

int passed=0, failed=0;
void Test(string n, bool yes){Console.WriteLine($"{(yes ? "PASS" : "FAIL")} {n}"); if(yes)passed++;else failed++;}
string Release(string tag, bool checksum=true) => "{\"tag_name\":\"" + tag + "\",\"assets\":[{\"name\":\"Emby.YouTubePlugin.dll\",\"browser_download_url\":\"https://example.invalid/synthetic.dll\",\"size\":10" + (checksum ? ",\"digest\":\"sha256:" + new string('a',64) + "\"" : "") + "}]}";
HttpResponseMessage Response(HttpStatusCode code, string content="") => new(code){Content=new StringContent(content,Encoding.UTF8,"application/json")};
async Task<(object? Release,string? Error)> Check(bool force, HttpClient http){var t=(Task)refresh.Invoke(null,new object[]{force,CancellationToken.None,http})!; await t; var result=t.GetType().GetProperty("Result")!.GetValue(t)!; return (result.GetType().GetProperty("Release")!.GetValue(result),(string?)result.GetType().GetProperty("Error")!.GetValue(result));}
async Task<string?> Install(HttpClient http)=>await (Task<string?>)install.Invoke(null,new object[]{CancellationToken.None,http})!;
var originalHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(asm.Location)));
foreach(var test in new (string Name, Func<HttpResponseMessage> Failure,string Error)[]{
 ("503",()=>Response(HttpStatusCode.ServiceUnavailable),"503"),
 ("404",()=>Response(HttpStatusCode.NotFound),"404"),
 ("malformed JSON",()=>Response(HttpStatusCode.OK,"{"),"could not be reached"),
 ("non-object JSON",()=>Response(HttpStatusCode.OK,"[]"),"no readable version"),
 ("invalid release version",()=>Response(HttpStatusCode.OK,"{\"tag_name\":\"broken\"}"),"no readable version"),
 ("draft",()=>Response(HttpStatusCode.OK,"{\"tag_name\":\"V99.0.0.0\",\"draft\":true}"),"no readable version"),
 ("HTTP exception",()=>throw new HttpRequestException("synthetic"),"could not be reached"),
 ("timeout",()=>throw new TaskCanceledException("synthetic"),"could not be reached")}){
 using var seedHandler=new MockHandler(()=>Response(HttpStatusCode.OK, Release("V99.0.0.0")));
 using var seed=new HttpClient(seedHandler); var initial=await Check(true,seed);
 Test($"{test.Name}: seed successful",initial.Release!=null && initial.Error==null && seedHandler.MetadataCalls==1);
 using var handler=new MockHandler(test.Failure); using var http=new HttpClient(handler);
 var error=await Install(http);
 Test($"{test.Name}: explicit error, no asset request",error?.Contains(test.Error,StringComparison.OrdinalIgnoreCase)==true && handler.MetadataCalls==1 && handler.AssetCalls==0);
 var cached=await Check(false,http);
 Test($"{test.Name}: immediate status negative-cache",cached.Release==null && cached.Error?.Contains(test.Error,StringComparison.OrdinalIgnoreCase)==true && handler.MetadataCalls==1);
 var status=Status();
 Test($"{test.Name}: stale cached release is not installable in status",status.Error!=null && !status.CanInstall && status.InstallBlockedReason!=null);

}
using(var seedHandler=new MockHandler(()=>Response(HttpStatusCode.OK, Release("V99.0.0.0"))))
using(var seed=new HttpClient(seedHandler)){
 var one=await Check(true,seed); var two=await Check(false,seed);
 Test("normal success cache",one.Release!=null && two.Release!=null && seedHandler.MetadataCalls==1);
}
using(var failHandler=new MockHandler(()=>Response(HttpStatusCode.ServiceUnavailable)))
using(var http=new HttpClient(failHandler)){
 await Check(true,http); lastFailure.SetValue(null,DateTime.UtcNow.AddSeconds(-31)); await Check(false,http);
 Test("negative-cache expires after 30 seconds",failHandler.MetadataCalls==2);
}
using(var recoveryHandler=new MockHandler(()=>Response(HttpStatusCode.OK, Release("V100.0.0.0",false))))
using(var recovery=new HttpClient(recoveryHandler)){
 var e=await Install(recovery);
 Test("forced install refresh bypasses negative-cache and uses fresh manifest",recoveryHandler.MetadataCalls==1 && recoveryHandler.AssetCalls==0 && e?.Contains("no checksum",StringComparison.OrdinalIgnoreCase)==true);
 var check=await Check(false,recovery);
 Test("fresh success resets negative-cache",check.Release!=null && check.Error==null && recoveryHandler.MetadataCalls==1);
}
var restartStatus=(Emby.YouTubePlugin.YouTubePluginRestartStatus)buildRestartStatus.Invoke(null,null)!;
Test("missing session service is unknown, not zero", restartStatus.ActivePlaybacks==null && Status().ActivePlaybacks==null);
Test("no pending update or host in fixture", restartStatus.PendingRestartVersion==null && !restartStatus.CanSelfRestart);
Test("test plugin DLL never modified", originalHash==Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(asm.Location))) && !File.Exists(asm.Location+".download") && !File.Exists(asm.Location+".replaced"));
Console.WriteLine($"{passed} passed; {failed} failed");return failed==0 ? 0 : 1;
sealed class MockHandler(Func<HttpResponseMessage> metadata):HttpMessageHandler {
 public int MetadataCalls {get;private set;} public int AssetCalls {get;private set;}
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token){
  if(req.RequestUri!.Host=="api.github.com" && req.RequestUri.AbsolutePath.EndsWith("/releases/latest",StringComparison.Ordinal)) { MetadataCalls++; return Task.FromResult(metadata()); }
  AssetCalls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
 }
}
