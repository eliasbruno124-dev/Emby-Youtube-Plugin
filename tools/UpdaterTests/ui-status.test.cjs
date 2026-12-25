// Offline test of the actual configuration-page functions, no network or Emby restart.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const js = fs.readFileSync(path.resolve(__dirname, '../../Configuration/YouTubeConfiguration.js'), 'utf8');
const start = js.indexOf('    function requestUpdateStatus(');
const end = js.indexOf('    return class extends BaseView', start);
assert.ok(start >= 0 && end > start);
let confirms=0, confirmResult=true, loadingDepth=0;
const sandbox={console, Date, require:(_modules,cb)=>cb(()=>{confirms++;return confirmResult?Promise.resolve():Promise.reject(new Error('cancel'));}), loading:{show:()=>loadingDepth++,hide:()=>loadingDepth--},window:{confirm:()=>false}};
vm.createContext(sandbox); vm.runInContext(js.slice(start,end)+'\nthis.renderUpdateStatus=renderUpdateStatus; this.restartBlockReason=restartBlockReason;', sandbox);
let passed=0;
function test(name, fn){return Promise.resolve().then(fn).then(()=>{passed++;console.log('PASS',name);});}
const el=()=>({style:{},textContent:'',disabled:false,querySelector(){return this.span??={textContent:''}},scrollIntoView(){}});
function fixture(status, responses=[], options={}){
 const elems={}; const view={isConnected:true,querySelector(id){return elems[id]??=el()}};
 const calls=[]; let restarts=0; const api={getUrl:(route,params)=>({route,params}),ajax:async({type,url})=>{calls.push({type,...url});const r=responses.shift();if(r instanceof Error) throw r;return r;},restartServer:async()=>{restarts++;}};
 if(options.fallback)delete api.restartServer;
 sandbox.renderUpdateStatus(view,api,status);return {view,elems,calls,get restarts(){return restarts}};
}
const installed='2.1.2.3', pending='2.1.2.4';
const ready={InstalledVersion:installed,LatestVersion:installed,UpdateAvailable:false,CanInstall:false,CheckedAt:'2026-12-25T18:00:00Z'};
const pendingStatus={...ready,PendingRestartVersion:pending,CanSelfRestart:true,ActivePlaybacks:0};
const restart=(count,extra={})=>({PendingRestartVersion:pending,CanSelfRestart:true,ActivePlaybacks:count,...extra});
(async()=>{
 await test('offline/unknown visible, no install or restart, Retry button',()=>{const f=fixture({InstalledVersion:installed,Error:'GitHub could not be reached.'});assert.equal(f.elems['#ytUpdateCard'].style.display,'');assert.equal(f.elems['#ytUpdateTitle'].textContent,'Update status unavailable');assert.equal(f.elems['#btnInstallUpdate'].style.display,'none');assert.equal(f.elems['#btnRestartServer'].style.display,'none');assert.equal(f.elems['#btnCheckUpdate'].span.textContent,'Retry update check');});
 await test('stale available update with error cannot install',async()=>{const f=fixture({InstalledVersion:installed,LatestVersion:pending,UpdateAvailable:true,CanInstall:true,Error:'offline'});await f.elems['#btnInstallUpdate'].onclick();assert.equal(f.calls.length,0);assert.equal(f.elems['#ytUpdateTitle'].textContent,'Update status unavailable');});
 await test('manual retry is forced and renders recovery',async()=>{const f=fixture({InstalledVersion:installed,Error:'offline'},[ready]);await f.elems['#btnCheckUpdate'].onclick();assert.equal(f.calls[0].params.Refresh,true);assert.equal(f.elems['#ytUpdateTitle'].textContent,'Plugin is up to date');assert.equal(f.elems['#btnCheckUpdate'].disabled,false);});
 await test('failed retry remains visibly unknown',async()=>{const f=fixture(ready,[new Error('offline')]);await f.elems['#btnCheckUpdate'].onclick();assert.equal(f.elems['#ytUpdateTitle'].textContent,'Update status unavailable');assert.equal(f.elems['#btnInstallUpdate'].style.display,'none');});
 await test('missing result is not success',async()=>{const f=fixture(ready,[null]);await f.elems['#btnCheckUpdate'].onclick();assert.equal(f.elems['#ytUpdateTitle'].textContent,'Update status unavailable');});
 for (const [name,val] of [['unknown',null],['missing',undefined],['active',1],['negative',-1],['string zero','0']]) await test('restart blocks '+name+' count',async()=>{const f=fixture(pendingStatus,[restart(val)]);const before=confirms;await f.elems['#btnRestartServer'].onclick();assert.equal(confirms,before);assert.equal(f.restarts,0);assert.equal(f.calls.length,1);assert.equal(f.calls[0].route,'YouTubePlugin/Update/RestartStatus');});
 await test('fresh status wins over old zero and after-confirm race',async()=>{const f=fixture(pendingStatus,[restart(0),restart(2)]);const before=confirms;await f.elems['#btnRestartServer'].onclick();assert.equal(confirms,before+1);assert.equal(f.restarts,0);assert.equal(f.calls.length,2);assert.match(f.elems['#ytUpdateMessage'].textContent,/2 playbacks/);});
 await test('unknown after confirmation is fail closed',async()=>{const f=fixture(pendingStatus,[restart(0),restart(null)]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);assert.match(f.elems['#ytUpdateMessage'].textContent,/could not be checked/);});
 await test('changed pending version blocks restart',async()=>{const f=fixture(pendingStatus,[restart(0,{PendingRestartVersion:'3.0.0.0'})]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);});
 await test('restart capability false blocks restart',async()=>{const f=fixture(pendingStatus,[restart(0,{CanSelfRestart:false})]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);});
 await test('explicit confirmation cancel skips second check and restart',async()=>{confirmResult=false;const f=fixture(pendingStatus,[restart(0)]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);assert.equal(f.calls.length,1);confirmResult=true;});
 await test('explicit confirmation and two fresh zero checks allow existing restart once',async()=>{const f=fixture(pendingStatus,[restart(0),restart(0)]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,1);assert.equal(f.calls.length,2);assert.equal(f.elems['#btnRestartServer'].disabled,true);});
 await test('disconnected view never restarts',async()=>{const f=fixture(pendingStatus,[restart(0),restart(0)]);f.view.isConnected=false;await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);});
 await test('restart status network error never restarts',async()=>{const f=fixture(pendingStatus,[new Error('offline')]);await f.elems['#btnRestartServer'].onclick();assert.equal(f.restarts,0);assert.match(f.elems['#ytUpdateMessage'].textContent,/could not/);});
 console.log(`${passed} passed; 0 failed`);
})().catch(err=>{console.error(err);process.exitCode=1;});