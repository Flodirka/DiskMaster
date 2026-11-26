param([string]$Package = 'publish', [ValidateRange(0, 1000000)][int]$AdditionalFiles = 0, [string]$GraphScreenshot)

$ErrorActionPreference='Stop'
$env:DISKMASTER_AUDIT_GRAPH_SCREENSHOT = $GraphScreenshot
$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('DiskMaster-smoke-' + [guid]::NewGuid()))
$profile = $fixture.FullName
$env:DISKMASTER_AUDIT_PROFILE=$profile
$env:DISKMASTER_AUDIT_FILES=$AdditionalFiles
$env:DISKMASTER_AUDIT_CLEANUP = Join-Path $PSScriptRoot ('../artifacts/verification/cleanup-fixture-' + [guid]::NewGuid().ToString('N'))
$application = Join-Path $profile 'app'
Copy-Item -LiteralPath (Resolve-Path -LiteralPath $Package).Path -Destination $application -Recurse
$runtimeConfig = Join-Path $application 'DiskMaster.runtimeconfig.json'
$runtime = Get-Content -LiteralPath $runtimeConfig -Raw | ConvertFrom-Json -AsHashtable
$runtime.runtimeOptions.configProperties['DiskMaster.DataDirectory'] = Join-Path $profile 'DiskMaster'
$runtime | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $runtimeConfig
$env:RCLONE_CONFIG = Join-Path $profile 'rclone.conf'
Set-Content -LiteralPath $env:RCLONE_CONFIG -Value ''
$env:DISKMASTER_AUDIT_RCLONE = Join-Path $profile 'rclone-call'
$shim=Join-Path $profile 'diskmaster-test-agent'
$null=New-Item -ItemType Directory -Path $shim
$env:DISKMASTER_TEST_AGENT_PROMPT=Join-Path $shim 'prompt.txt'
$source=Join-Path $shim 'FixtureAgent.cs'
@'
using System;
using System.IO;
using System.Threading;
public class FixtureAgent {
    public static void Main(string[] args) {
        if (args.Length >= 3 && args[args.Length - 3] == "mcp" && args[args.Length - 2] == "list") {
            Console.WriteLine("[{\"name\":\"unrelated\",\"enabled\":true}]");
            return;
        }
        string launch = Environment.GetEnvironmentVariable("DISKMASTER_TEST_AGENT_PROMPT");
        File.WriteAllLines(launch, args);
        for (int i = 0; i < 400 && !File.Exists(launch + ".done"); i++) Thread.Sleep(100);
    }
}
'@ | Set-Content -LiteralPath $source
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:exe "/out:$shim/codex.exe" $source
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$fixtureRclone = Join-Path $profile 'FixtureRclone.cs'
@'
using System;
using System.IO;
public class FixtureRclone {
    public static int Main(string[] args) {
        switch (args[0]) {
            case "listremotes":
                Console.WriteLine("[{\"name\":\"fixture:\",\"type\":\"alias\"},{\"name\":\"unavailable:\",\"type\":\"drive\"}]");
                break;
            case "config":
                Console.WriteLine("[]");
                break;
            case "about": if (args[1] == "unavailable:") return 1;
                File.AppendAllText(Environment.GetEnvironmentVariable("DISKMASTER_AUDIT_RCLONE") + "-about", "1");
                Console.WriteLine("{\"total\":80000,\"free\":60000,\"used\":20000}");
                break;
            case "lsjson":
                File.AppendAllText(Environment.GetEnvironmentVariable("DISKMASTER_AUDIT_RCLONE") + "-lsjson", "1");
                Console.WriteLine("[\n{\"Path\":\"example.txt\",\"Name\":\"example.txt\",\"IsDir\":false,\"Size\":12}\n]");
                break;
            default:
                return 1;
        }
        return 0;
    }
}
'@ | Set-Content -LiteralPath $fixtureRclone
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:exe "/out:$application/rclone/rclone.exe" $fixtureRclone
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$env:Path=$shim+';'+$env:Path
$confirmSource = Join-Path $profile 'ConfirmFixture.cs'
@'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
class ConfirmFixture {
    delegate bool Visit(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(Visit visit, IntPtr state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    static int Main(string[] args) {
        uint expected = uint.Parse(args[0]);
        int button = args[1] == "yes" ? 6 : 7;
        bool clicked = false;
        for (int i=0; i<200 && !clicked; i++) {
            EnumWindows((window,state)=>{
                uint process; GetWindowThreadProcessId(window,out process);
                if (process != expected) return true;
                var caption = new StringBuilder(256); GetWindowText(window,caption,256);
                if (caption.ToString() != "Confirm cleanup") return true;
                var control = GetDlgItem(window,button);
                if (control == IntPtr.Zero) return true;
                clicked = true; SendMessage(control,0x00F5,IntPtr.Zero,IntPtr.Zero); return false;
            },IntPtr.Zero);
            if (!clicked) Thread.Sleep(50);
        }
        return clicked ? 0 : 1;
    }
}
'@ | Set-Content -LiteralPath $confirmSource
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:exe "/out:$profile/ConfirmFixture.exe" $confirmSource
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start()
$env:DISKMASTER_AUDIT_PORT=$listener.LocalEndpoint.Port
$listener.Stop()
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS='--remote-debugging-port='+$env:DISKMASTER_AUDIT_PORT
$fixtureStart = [Diagnostics.ProcessStartInfo]::new((Join-Path $application 'DiskMaster.exe'))
$fixtureStart.UseShellExecute = $false
$fixtureStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$p = [Diagnostics.Process]::Start($fixtureStart)
$env:DISKMASTER_AUDIT_PID = $p.Id
Write-Host "Started isolated DiskMaster fixture"
try {
@'
const {existsSync,readFileSync,writeFileSync}=require('node:fs');
const {join,dirname}=require('node:path');
const {spawn,spawnSync}=require('node:child_process');
const {createInterface}=require('node:readline');
const http=require('node:http');
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const targets=()=>new Promise(resolve=>{
  const req=http.get({hostname:'127.0.0.1',port:process.env.DISKMASTER_AUDIT_PORT,path:'/json/list'},r=>{
    let data='';r.on('data',s=>data+=s);r.on('end',()=>{try{resolve(JSON.parse(data))}catch{resolve([])}});
  });req.on('error',()=>resolve([]));
});
async function until(f,label){
  const t=performance.now();
  while(performance.now()-t<12000){
    const v=await f();
    if(v)return v;
    await sleep(40);
  }
  throw Error('Timeout: '+label);
}
(async()=>{
  const target=await until(async()=> (await targets()).find(t=>t.url.includes('diskmaster.local/index.html')),'app navigation');
  const ws=new WebSocket(target.webSocketDebuggerUrl);
  const pending=new Map(), errors=[];
  let id=0, apiFixture;
  ws.onmessage=({data})=>{
    const m=JSON.parse(data);
    if(m.method==='Runtime.exceptionThrown')errors.push(m.params.exceptionDetails.text);
    if(pending.has(m.id)){pending.get(m.id)(m);pending.delete(m.id)}
  };
  await new Promise((resolve,reject)=>{ws.onopen=resolve;ws.onerror=reject});
  const send=(method,params={})=>new Promise((res,rej)=>{
    const next=++id;
    pending.set(next,m=>m.error?rej(Error(JSON.stringify(m.error))):res(m.result));
    ws.send(JSON.stringify({id:next,method,params}));
  });
  const ev=async expression=>{
    const r=await send('Runtime.evaluate',{expression:'(()=>{const result=('+expression+');return result instanceof Element ? true : result})()',returnByValue:true,awaitPromise:true});
    if(r.exceptionDetails)throw Error(r.exceptionDetails.exception?.description||r.exceptionDetails.text);
    return r.result.value;
  };
  const wait=(expression,label)=>until(()=>ev(expression),label);
  const click=selector=>ev('document.querySelector('+JSON.stringify(selector)+').click()');
  const reload=async()=>{
    const before=await ev('performance.timeOrigin');
    await send('Page.reload');
    await wait('performance.timeOrigin!=='+before+' && document.readyState==="complete" && document.querySelector(\'time[title="Last scan"]\') && document.querySelector(\'[aria-label="Refresh"]\')?.disabled===false','fresh document and native startup complete');
    await ev(`(()=>{
      window.fixtureMessages=[];window.fixtureSent=[];
      window.chrome.webview.addEventListener('message',({data})=>{if(['workspaceStatus','workspaceError','status','agentPlan'].includes(data.type))window.fixtureMessages.push({type:data.type,id:data.id,busy:data.busy,text:data.text})});
      const post=window.chrome.webview.postMessage.bind(window.chrome.webview);
      window.chrome.webview.postMessage=message=>{window.fixtureSent.push(message);post(message)};
      return true;
    })()`);
  };
  try{
    await send('Runtime.enable');
    const db=join(process.env.DISKMASTER_AUDIT_PROFILE,'DiskMaster','catalog.sqlite');
    await until(()=>existsSync(db),'isolated SQLite database');
    await wait("document.documentElement.lang==='en' && document.querySelector('#tab-files')",'default English Files');
    const seed=spawnSync('python',['-c',[
      'import json, os, sqlite3, sys',
      'db=sqlite3.connect(sys.argv[1], timeout=10)',
      's=chr(92); root=os.path.splitdrive(sys.argv[1])[0]+s; cloud="rclone:fixture"; branch=root+"DiskMasterFixture"+s',
      'now="2026-10-23T12:00:00Z"',
      'db.execute("insert into sources values(?,?,?,?,?)",(root,root,0,now,1))',
      'db.execute("insert into sources values(?,?,?,?,?)",(cloud,"fixture:",1,now,0))',
      'rows=[(root,branch+"linked-only.bin","linked-only.bin",32,32,"docs"),(root,root+"visible-fixture.txt","visible-fixture.txt",1024,1024,"docs"),(cloud,"fixture:cloud-only.bin","cloud-only.bin",2048,None,"docs"),(cloud,"fixture:cloud-visible.bin","cloud-visible.bin",1024,None,"docs")]',
      'rows += [(root,branch+"steamapps"+s+"common"+s+"Fixture Game"+s+n,n,2000000,2000000,"games") for n in ("game.exe","assets.bin")]',
      'rows += [(root,branch+"npm-cache"+s+"project"+str(i)+s+"node_modules"+s+"generated-"+str(i)+".bin","generated-"+str(i)+".bin",1000000,1000000,"caches") for i in range(300)]',
      'rows += [(root,root+"unknown-allocation.txt","unknown-allocation.txt",2048,None,"docs")]',
      'profile=os.path.expanduser("~"); local=os.path.join(profile,"AppData","Local")',
      'engine=os.path.join(os.path.dirname(sys.argv[1]),"UE_5.9"); os.makedirs(os.path.join(engine,"Engine","Build"),exist_ok=True)',
      'with open(os.path.join(engine,"Engine","Build","Build.version"),"w") as f: f.write("{}")',
      'managed=[os.path.join(profile,".claude","plugins","plugin.json"),os.path.join(profile,".local","share","claude","versions","claude.exe"),os.path.join(profile,".local","bin","claude.exe"),branch+"hub"+s+"models--fixture--Inkling"+s+"snapshots"+s+"revision"+s+"weights.gguf",branch+"hub"+s+"models--fixture--Inkling"+s+"snapshots"+s+"revision"+s+"mmproj.gguf",os.path.join(profile,".lmstudio","extensions","backends","runtime","ggml-cuda.dll"),os.path.join(local,"Programs","LM Studio","resources","bundled-models","embed.gguf"),os.path.join(profile,"AppData","Local","UnrealEngine","Common","Zen","Data","cas","one.ucas"),os.path.join(profile,"AppData","Local","UnrealEngine","Common","Zen","Data","cache","two.ucas")]',
      'rows += [(root,path,os.path.basename(path),32768,32768,"dev") for path in managed]',
      'rows += [(root,os.path.join(engine,"Engine",folder,name),name,32768,32768,"dev") for folder,name in [("Binaries","engine.dll"),("Plugins","plugin.dll")]]',
      'db.executemany("insert into files(source,path,name,size,allocated,modified,kind,category) values(?,?,?,?,?,? ,?,?)",((a,b,c,d,e,now,"Other",f) for a,b,c,d,e,f in rows))',
      'extra=int(os.environ["DISKMASTER_AUDIT_FILES"])',
      'db.execute("update files set modified=? where size=32768",("2000-01-01T00:00:00Z",))',
      'db.executemany("insert into files(source,path,name,size,allocated,modified,kind,category) values(?,?,?,?,?,?,?,?)",((root,branch+"benchmark"+s+str(i//400)+s+f"report-{i:07}.txt",f"report-{i:07}.txt",128,128,now,"Other","docs") for i in range(extra)))',
      'quota={"Id":cloud,"Name":"fixture:","Capabilities":3,"QuotaKind":1,"Total":10000,"Free":4000,"Used":6000,"Backend":"alias"}',
      'db.execute("insert into summaries values(?,?,?)",("quota:"+cloud,"1",json.dumps(quota).encode()))',
      'db.commit()',
      'with open(os.path.join(os.path.dirname(sys.argv[1]),"projects.json"),"w") as f: json.dump([{"Id":"fixtureproject","Name":"Fixture Project","Entries":[{"Source":root,"Path":branch+"linked-only.bin","Directory":False},{"Source":cloud,"Path":"fixture:cloud-only.bin","Directory":False}]}],f)',
      'print(len(rows)+extra)'
    ].join('\n'),db],{encoding:'utf8',timeout:30000});
    if(seed.status!==0)throw Error(seed.error?.message||seed.stderr);
    console.log('Seeded isolated catalog');
    const fixtureRows=Number(seed.stdout.trim());
    const reports=join(process.env.DISKMASTER_AUDIT_PROFILE,'DiskMaster','reports.sqlite');
    await until(()=>existsSync(reports),'isolated report archive');
    const fixtures=spawnSync('python',['-c',[
      'import gzip,hashlib,json,pathlib,sqlite3,sys',
      'db=sqlite3.connect(sys.argv[1],timeout=10)',
      'parent=pathlib.Path(sys.argv[1]).parent',
      'catalog=sqlite3.connect(parent/"catalog.sqlite",timeout=10)',
      'for source,updated in catalog.execute("select id,updated from sources where cloud=0").fetchall():',
      '    catalog.execute("insert into summaries values(?,?,?)",("local-checkpoint:"+source,updated,json.dumps({"Since":updated,"NeedsScan":True}).encode()))',
      'catalog.commit()',
      'target=parent/"verified.txt"; target.write_bytes(b"fixture")',
      'src=parent/"original.txt"',
      'folder=lambda parent,path: {"Parent":parent,"Path":path,"Logical":7,"Allocated":8,"Files":[]}',
      'scan={"Folders":[folder(-1,"Fixture scan root"),folder(0,"Fixture nested")],"Issues":[{"Path":"fixture-denied","Reason":"Fixture access issue"}],"Status":"Scan complete"}',
      'dups={"Groups":[{"Evidence":"Fixture","Size":7,"LocalExact":False,"Files":[{"Id":1,"Path":"fixture:duplicate-1","Size":7,"Cloud":True},{"Id":2,"Path":"fixture:duplicate-2","Size":7,"Cloud":True}]}]}',
      'plan={"Items":[{"Path":str(src),"Source":"Fixture","Size":7,"Destination":"Fixture","Reason":"Test verified move","SourceRecordId":1,"SourceId":"local","DestinationId":"local","DestinationPath":str(target),"Fingerprints":{"sha256":hashlib.sha256(b"fixture").hexdigest()}}],"StaleCloudQuota":False}',
      'for kind,title,status,payload in [("scan","Fixture scan","Complete",scan),("duplicates","Fixture duplicates","Complete",dups),("plan","Fixture plan","Draft",plan)]:',
      '    db.execute("insert into reports(kind,created,title,status,payload) values(?,?,?,?,?)",(kind,"2026-11-23T12:01:00Z",title,status,gzip.compress(json.dumps(payload).encode())))',
      'db.commit()'
    ].join('\n'),reports],{encoding:'utf8'});
    if(fixtures.status!==0)throw Error(fixtures.stderr);
    await reload();
    const main='#workspace-panel', panel='#history-content', historyButton='button[aria-label="History"]';
    const has=(selector,value)=>'Boolean(document.querySelector('+JSON.stringify(selector)+')?.innerText.includes('+JSON.stringify(value)+'))';
    const clickText=(selector,value)=>wait('(()=>{const b=[...document.querySelectorAll('+JSON.stringify(selector)+')].find(el=>!el.disabled && el.textContent.trim()==='+JSON.stringify(value)+');if(!b)return false;b.click();return true})()',value);
    await wait('document.querySelector("#tab-files") && document.querySelector(".index-status")','reloaded workspace');
    if(!await ev('document.querySelectorAll(".tool-dock button[aria-label=History]").length===1')) throw Error('duplicate History entry point');
    await click(historyButton);
    await wait(has(panel,'Duplicate scan')+' && '+has(panel,'Scan'),'history has both scan types');
    await clickText(panel+' .provider-row strong','Scan');
    await wait(has(panel,'Fixture scan root'),'saved report opened within History');
    await clickText(panel+' .folder-link span','Fixture nested');
    await wait(has(panel+' .report-header','Fixture nested'),'saved folder navigation');
    await clickText(panel+' button','Issues (1)');
    await wait(has(panel,'Fixture access issue'),'saved issues are visible in the same modal');
    await clickText(panel+' button','Back');
    await clickText(panel+' .provider-row strong','Duplicate scan');
    await wait(has(panel,'duplicate-1'),'saved duplicate report opened within History');
    if(!await ev('document.querySelectorAll("dialog[open]").length===1 && document.querySelector("#tab-files").getAttribute("aria-selected")==="true"')) throw Error('History replaced the workspace');
    await click('.history-dialog [aria-label="Close"]');
    console.log('PASS one History dialog opens both scan types, folder details and issues while Files stays active');
    await click('#tab-placement');
    await wait(has(main,'Draft')+' && '+has(main,'Manual placement'),'single restored draft');
    await ev('(()=>{window.fixtureIdle=0;window.chrome.webview.addEventListener("message",e=>{if(e.data.type==="workspaceStatus" && e.data.busy===false)window.fixtureIdle++});return true})()');
    await clickText(main+' button','Verify moves');
    await wait('window.fixtureIdle>=1 && '+has(main,'In progress')+' && '+has(main,'The destination file is verified'),'native plan verification');
    await clickText(main+' button','Verify moves');
    await wait('window.fixtureIdle>=2 && '+has(main,'In progress'),'second run finished');
    await click(historyButton);
    await wait('document.querySelector("#history-tab-plans")?.getAttribute("aria-selected")==="true" && document.querySelectorAll("#history-content .provider-row").length===2','two plan applications');
    await clickText(panel+' .provider-row strong','Verify manual moves');
    await wait(has(panel,'verified.txt')+' && '+has(panel,'Verified'),'application shows file paths and outcome');
    await click('.history-dialog [aria-label="Close"]');
    await reload();
    await wait('document.querySelector("#tab-placement")','ready after reload');
    await click('#tab-placement');
    await wait(has(main,'In progress'),'started plan persisted');
    console.log('PASS one plan restored, transitions from Draft to In progress, records two native runs, and persists after reload');
    await ev("(()=>{window.fixtureIdle=0;window.fixtureHealth=[];window.chrome.webview.addEventListener('message',e=>{if(e.data.type==='workspaceStatus' && e.data.busy===false)window.fixtureIdle++;if(['health','healthError','indexStatus','workspaceError','status','volumes'].includes(e.data.type))window.fixtureHealth.push({type:e.data.type,text:e.data.text,count:e.data.entries?.length,version:e.data.version,volumes:e.data.volumes?.length})});return true})()");
    const healthStarted=performance.now();
    await click('#tab-health');
    try {
      await wait('document.querySelector(".ho-meter-column i")','Health graph rendered');
    } catch(error) {
      console.log('Health diagnostics: '+JSON.stringify(await ev('({current:document.querySelector("#workspace-panel")?.innerText,index:document.querySelector(".index-status")?.innerText,received:window.fixtureHealth})'))+' '+JSON.stringify(errors));
      throw error;
    }
    console.log('PASS Health rendered in '+Math.round(performance.now()-healthStarted)+' ms for '+fixtureRows+' fixture file records');
    const warmStarted=performance.now();
    await click('#tab-files');
    await click('#tab-health');
    await wait('document.querySelector(".ho-meter-column i")','cached Health revisit');
    console.log('PASS cached Health revisit in '+Math.round(performance.now()-warmStarted)+' ms');
    const captureObjects=async name=>{
      if(!process.env.DISKMASTER_AUDIT_GRAPH_SCREENSHOT)return;
      await send('Emulation.setDeviceMetricsOverride',{width:1120,height:780,deviceScaleFactor:1,mobile:false});
      const result=await send('Page.captureScreenshot',{format:'png'});
      writeFileSync(join(dirname(process.env.DISKMASTER_AUDIT_GRAPH_SCREENSHOT),name+'.png'),Buffer.from(result.data,'base64'));
    };
    await clickText('.ho-cat .ho-name','AI Tools & Models');
    await wait(has('.ho-object-table','Claude Code')+' && '+has('.ho-object-table','fixture/Inkling'),'tool and model objects');
    if(!await ev('document.querySelectorAll(".ho-object-scroll .actions").length===0 && document.querySelectorAll(".ho-object-scroll .ho-object-table tbody tr").length===2'))throw Error('AI category has special controls or split model/tool rows');
    if(!await ev('![...document.querySelectorAll(".ho-age")].some(e=>e.innerText.includes("26"))'))throw Error('Package dates displayed as last-use age');
    await captureObjects('managed-ai');
    await clickText('.ho-object-table .name-link','Claude Code');
    await wait('document.querySelector("#object-locations-title")?.closest("dialog")?.open && document.querySelectorAll("dialog[open] .ho-object-table tbody tr").length===3','same object table exposes the tool locations');
    await captureObjects('managed-locations');
    await click('dialog[open] [aria-label=Close]');
    await clickText('.ho-cat .ho-name','Applications');
    await wait(has('.ho-object-table','LM Studio'),'LM Studio application object');
    if(!await ev('document.querySelectorAll(".ho-object-scroll .ho-object-table tbody tr").length===1 && !document.querySelector(".ho-object-scroll .ho-object-table").innerText.includes("ggml-cuda")'))throw Error('LM Studio files escaped application grouping');
    await captureObjects('managed-apps');
    await clickText('.ho-cat .ho-name','Development');
    await wait(has('.ho-object-table','Unreal Engine shared data'),'Unreal shared storage object');
    if(!await ev('document.querySelectorAll(".ho-object-scroll .ho-object-table tbody tr").length===2 && document.querySelector(".ho-object-scroll .ho-object-table").innerText.includes("Unreal Engine 5.9") && !document.querySelector(".ho-object-scroll .ho-object-table").innerText.includes(".ucas")'))throw Error('Unreal engine or shared storage escaped grouping');
    await captureObjects('managed-development');
    console.log('PASS one universal object table, grouped tools/models/LM Studio/Unreal, real locations and package timestamp labels');
    for (const [width,height,rows] of [[1120,620,7],[560,620,7],[560,420,3]]) {
      await send('Emulation.setDeviceMetricsOverride',{width,height,deviceScaleFactor:1,mobile:false});
      await wait('(()=>{const graph=document.querySelector(".ho-graph");const cells=graph.querySelectorAll(".ho-meter-column");const first=cells[0]?.getBoundingClientRect();const last=cells[cells.length-1]?.getBoundingClientRect();const tiles=[...cells[0].children].map(e=>e.getBoundingClientRect()).filter(e=>e.width);return graph.scrollWidth<=graph.clientWidth && graph.clientWidth-(last.right-first.left)<16 && tiles.every(tile=>tile.width===8 && tile.height===8) && tiles.length==='+rows+'})()','original graph geometry at '+width+' × '+height);
      if(width===1120 && process.env.DISKMASTER_AUDIT_GRAPH_SCREENSHOT) {
        const clip=await ev('(()=>{const box=document.querySelector(".ho-graph").getBoundingClientRect();return {x:box.x,y:box.y,width:box.width,height:box.height,scale:1}})()');
        const capture=await send('Page.captureScreenshot',{format:'png',clip});
        writeFileSync(process.env.DISKMASTER_AUDIT_GRAPH_SCREENSHOT,Buffer.from(capture.data,'base64'));
      }
    }
    await clickText('#workspace-panel .ho-cat .ho-name','Unaccounted used space');
    await wait(has('.ho-object-scroll','Reported used')+' && '+has('.ho-object-scroll','Measured')+' && '+has('.ho-object-scroll','Difference'),'gap shows reported, measured and difference');
    await wait('parseInt(getComputedStyle(document.querySelector(".index-status")).paddingInlineStart,10)===12','status control padding');
    await click('[aria-label="Settings"]');
    await clickText('dialog[open] button','Connections');
    await wait('window.fixtureIdle>=1 && '+has('dialog[open]','Quota retrieved.')+' && '+has('dialog[open]','Could not check free space.'),'English connection statuses');
    await click('dialog[open] button[aria-label="Close"]');
    await click('[aria-label="Settings"]');
    await clickText('dialog[open] button','RU');
    await clickText('dialog[open] button','Подключения');
    await wait('window.fixtureIdle>=2 && '+has('dialog[open]','Квота получена')+' && '+has('dialog[open]','Не удалось проверить свободное место'),'Russian connection statuses');
    await click('dialog[open] button[aria-label="Закрыть"]');
    await click('[aria-label="Настройки"]');
    await clickText('dialog[open] button','EN');
    await click('dialog[open] button[aria-label="Close"]');
    console.log('PASS native Connections renders successful and failed quotas in English and Russian');
    await wait('document.querySelector("button[aria-label=Refresh]")?.disabled===false','connection checks finished');
    await ev('(()=>{window.fixturePlans=[];window.chrome.webview.addEventListener("message",e=>{if(["agentPlan","plan","workspaceError","status","workspaceStatus"].includes(e.data.type))window.fixturePlans.push(e.data)});return true})()');
    const seedPlan=(payload)=>{
      const saved=spawnSync('python',['-c','import gzip,sqlite3,sys\ndb=sqlite3.connect(sys.argv[1], timeout=5)\ndb.execute("insert into reports(kind,created,title,status,payload) values(?,?,?,?,?)",("agent-plan","2026-11-23T12:01:00Z","Fixture agent plan","Draft",gzip.compress(sys.argv[2].encode())))\ndb.commit()',reports,JSON.stringify(payload)],{encoding:'utf8'});
      if(saved.status!==0)throw Error(saved.stderr);
    };
    const legacy={Mode:'space',Revision:'',Goal:'Legacy goal prose',Items:[],Suggestions:['Legacy prose plan'],Request:{ScanRequestId:'fixture'}};
    seedPlan(legacy);
    await click('#tab-placement');
    try {
      await wait(has(main,'No file operations are proposed by this assessment.')+' && !'+has(main,'Legacy prose plan')+' && !'+has(main,'Legacy goal prose'),'legacy text draft has a compact empty state');
    } catch(error) {
      console.log('Plan diagnostic: '+JSON.stringify(await ev('({main:document.querySelector("#workspace-panel")?.innerText,status:document.querySelector("#workspace-main [role=status]")?.innerText,busy:!!document.querySelector(".workspace-progress"),messages:window.fixturePlans})')));
      throw error;
    }
    const mkFile=(Id,Path,Allocated)=>({Id,Path,Allocated,Size:Allocated,StorageId:'fixture-source',Source:'C:\\',Cloud:false,Name:Path.split('/').at(-1),Modified:'2026-11-23T12:00:00Z',Kind:'Other'});
    seedPlan({...legacy,Items:[{FileId:1,Source:'C:/fixture/move.txt',Destination:'D:/fixture/move.txt',Size:1024,Allocated:1024,State:'Ready',Reason:'Indexed target'}],
      Evidence:{SchemaVersion:2,CatalogRevision:'fixture',Coverage:[{Source:'C:',Files:5,Finding:'Internal assessment'}],
        Actions:[{Type:'recycle_duplicate',File:mkFile(2,'C:/fixture/duplicate.txt',1024),Keeper:mkFile(3,'D:/fixture/keep.txt',1024),Reason:'Verified duplicate'},
          {Type:'review',File:mkFile(4,'C:/fixture/review.txt',1024),Reason:'Review indexed target',Procedure:'Open the file in its owning application and confirm retention.',Completion:'Record the retention decision.'}]}});
    await click('#tab-placement');
    await wait(has(main,'Move selected (1)')+' && '+has(main,'review.txt')+' && !'+has(main,'Internal assessment'),'structured checklist without assessment prose');
    await click('.plan-action-table tbody tr:first-child input');
    await wait('(()=>{const b=[...document.querySelectorAll("#workspace-panel .section-heading button")].find(b=>b.textContent.includes("Move selected (0)"));return b?.disabled})()','deselecting a move disables Apply');
    await wait('window.fixturePlans.filter(m=>m.type==="agentPlan").at(-1)?.includedSteps?.includes("move:1")===false && !document.querySelector(".workspace-progress")','move selection persisted');
    await click('.plan-action-table tbody tr:nth-child(2) input');
    await wait('document.querySelector(".plan-action-table tbody tr:nth-child(2) button.agdv-btn--outline").disabled','deselecting a duplicate disables Recycle');
    await wait('window.fixturePlans.filter(m=>m.type==="agentPlan").at(-1)?.includedSteps?.join(",")==="action:1" && !document.querySelector(".workspace-progress")','manual-only selection persisted');
    await wait('document.querySelectorAll(".plan-action-table tbody input").length===3 && !document.querySelector(".workspace-progress")','every ready step has a checkbox');
    await clickText(main+' button','Activate selected steps (1)');
    await wait(has(main,'In progress')+' && !document.querySelector(".workspace-progress")','activation persisted');
    await reload();
    await wait('document.querySelector("#tab-placement")','reload');
    await click('#tab-placement');
    await wait('document.querySelectorAll(".plan-action-table tbody input:checked").length===1 && '+has(main,'In progress')+' && !document.querySelector(".workspace-progress")','selection and activation survive reload');
    await clickText(main+' button','Mark complete');
    await wait(has(main,'Marked complete by the user.')+' && !document.querySelector(".workspace-progress")','manual completion');
    if(await ev(has(main,'Review plan and index')))throw Error('Redundant plan refresh button remains');
    console.log('PASS every step has selection, activation persists and manual completion persists without a separate plan refresh button');
    const cleanupRoot=process.env.DISKMASTER_AUDIT_CLEANUP;
    const seeded=spawnSync('dotnet',['tests/bin/Release/net9.0-windows/Tests.dll','--ui-cleanup-fixture',join(process.env.DISKMASTER_AUDIT_PROFILE,'DiskMaster'),cleanupRoot],{encoding:'utf8'});
    if(seeded.status!==0)throw Error(seeded.stderr||seeded.stdout);
    await click('#tab-placement');
    await wait(has(main,'recycle.txt')+' && '+has(main,'Only the selected fixture file is proposed.'),'real validated cleanup draft');
    await clickText(main+' button','Activate selected steps (1)');
    await wait(has(main,'In progress')+' && !document.querySelector(".workspace-progress")','cleanup activated');
    const confirm=answer=>new Promise((resolve,reject)=>{
      const helper=spawn(join(process.env.DISKMASTER_AUDIT_PROFILE,'ConfirmFixture.exe'),[process.env.DISKMASTER_AUDIT_PID,answer]);
      helper.on('error',reject);helper.on('exit',code=>code===0?resolve():reject(Error('Fixture confirmation window missing')));
    });
    const declined=confirm('no');
    await clickText(main+' button','Review and recycle selected (1)');
    await declined;
    await wait('!document.querySelector(".workspace-progress")','cleanup declined');
    if(!existsSync(join(cleanupRoot,'recycle.txt')))throw Error('Declined cleanup removed a file');
    const accepted=confirm('yes');
    await clickText(main+' button','Review and recycle selected (1)');
    await accepted;
    await wait(has(main,'Moved to the Recycle Bin.')+' && !document.querySelector(".workspace-progress")','confirmed cleanup result');
    if(existsSync(join(cleanupRoot,'recycle.txt')) || !existsSync(join(cleanupRoot,'retain.txt')))throw Error('Cleanup did not preserve the unselected file');
    await wait('(()=>{const scroll=document.querySelector(".plan-table-scroll"),table=scroll?.querySelector("table");return table?.clientWidth>=760 && scroll.clientWidth<table.clientWidth && table.rows[1].cells[2].clientWidth>=250 && document.documentElement.scrollWidth<=innerWidth})()','narrow plan scrolls readable columns without page overflow');
    await send('Emulation.setDeviceMetricsOverride',{width:1120,height:720,deviceScaleFactor:1,mobile:false});
    const capture=await send('Page.captureScreenshot',{format:'png'});
    writeFileSync('artifacts/verification/plan-workflow.png',Buffer.from(capture.data,'base64'));
    console.log('PASS native cleanup cancellation preserves files; confirmed recycling removes only the selected disposable fixture file');
    const archivedChat={Id:'fixture-chat',BaseUrl:'http://127.0.0.1:11434/v1',Model:'fixture',Messages:[],Provider:'api',Turns:[
      {Id:'turn-one',User:'First question',Reply:'Reading indexed evidence.\n\nDraft 12',Replies:[{MessageId:'progress',Text:'Reading indexed evidence.'},{MessageId:'final',Text:'Draft **12**\n\n- First concrete step\n- Second concrete step'}]},
      {Id:'turn-two',User:'Second question',Reply:'Separate second answer.',Replies:[{MessageId:'second-final',Text:'Separate second answer.'}]},
      {User:'Older question',Reply:'Legacy reply.'}
    ]};
    const chatSeed=spawnSync('python',['-c','import gzip,sqlite3,sys\ndb=sqlite3.connect(sys.argv[1], timeout=5)\ndb.execute("insert into reports(kind,created,title,status,payload) values(?,?,?,?,?)",("agent-chat","2026-11-26T12:01:00Z","Fixture boundary chat","fixture",gzip.compress(sys.argv[2].encode())))\ndb.commit()',reports,JSON.stringify(archivedChat)],{encoding:'utf8'});
    if(chatSeed.status!==0)throw Error(chatSeed.stderr);
    await click('button[aria-controls="agent-chat-dock"]');
    await wait('!document.querySelector("#agent-chat-dock").hidden','chat opened');
    await clickText('#agent-chat-dock button','History');
    await clickText('#agent-chat-dock .agent-chat-name','Fixture boundary chat');
    await wait('document.querySelectorAll(".agent-turn")[0]?.querySelectorAll(".agent-reply").length===2 && document.querySelectorAll(".agent-turn")[1]?.querySelectorAll(".agent-reply").length===1 && document.querySelector(".agent-reply strong")?.textContent==="12" && document.querySelectorAll(".agent-reply li").length===2 && document.querySelectorAll(".agent-turn")[2]?.innerText.includes("Legacy reply.")','native saved message boundaries, safe formatting and legacy chat compatibility');
    const chatCapture=await send('Page.captureScreenshot',{format:'png'});
    writeFileSync('artifacts/verification/chat-messages.png',Buffer.from(chatCapture.data,'base64'));
    console.log('PASS native saved chat keeps progress, final and later answers separate, renders bold and lists and opens legacy replies');
    const apiRequests=[];
    let completions=0;
    apiFixture=http.createServer((request,response)=>{
      let body='';request.on('data',chunk=>body+=chunk);
      request.on('end',()=>{
        const input=JSON.parse(body);apiRequests.push(input);
        if(!input.stream){
          response.writeHead(200,{'Content-Type':'application/json'});
          response.end(JSON.stringify({choices:[{message:{role:'assistant',tool_calls:[{id:'connect',type:'function',function:{name:'diskmaster_connection_test',arguments:'{}'}}]}}]}));
          return;
        }
        response.writeHead(200,{'Content-Type':'text/event-stream'});
        const delta=value=>response.write('data: '+JSON.stringify({choices:[{delta:value}]})+'\n\n');
        if(completions++===0){
          delta({content:'Reading indexed evidence.'});
          delta({tool_calls:[{index:0,id:'schema',type:'function',function:{name:'diskmaster_plan_schema',arguments:'{}'}}]});
        }else delta({content:completions===2?'Draft **12**\n\n- First concrete step\n- Second concrete step':'Separate second answer.'});
        response.end('data: [DONE]\n\n');
      });
    });
    await new Promise(resolve=>apiFixture.listen(0,'127.0.0.1',resolve));
    await ev('window.chrome.webview.postMessage('+JSON.stringify({type:'agentChatTest',baseUrl:'http://127.0.0.1:'+apiFixture.address().port+'/v1',model:'fixture-model',apiKey:''})+')');
    await wait('[...document.querySelectorAll("#agent-chat-dock .agent-model-option")].some(button=>button.textContent.trim()==="fixture-model")','local fixture API connected');
    await click('#agent-chat-dock button[aria-label="New chat"]');
    await click('#agent-chat-dock .agent-model-trigger');
    await clickText('#agent-chat-dock .agent-model-option','fixture-model');
    const sendChat=async text=>{
      await ev('(()=>{const t=document.querySelector("#agent-chat-dock textarea");Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,"value").set.call(t,'+JSON.stringify(text)+');t.dispatchEvent(new Event("input",{bubbles:true}));return true})()');
      await click('#agent-chat-dock button[aria-label="Send message"]');
    };
    await sendChat('Analyze the fixture catalog.');
    await wait('document.querySelectorAll(".agent-turn").length===1 && document.querySelectorAll(".agent-reply").length===2 && document.querySelector(".agent-reply strong")?.textContent==="12" && !document.querySelector(\'#agent-chat-dock button[aria-label="Stop"]\')','real backend streams progress and final into separate messages');
    await sendChat('What changed?');
    await wait('document.querySelectorAll(".agent-turn").length===2 && document.querySelectorAll(".agent-turn")[1].querySelectorAll(".agent-reply").length===1 && document.querySelectorAll(".agent-reply").length===3 && !document.querySelector(\'#agent-chat-dock button[aria-label="Stop"]\')','second real turn keeps its own answer');
    if(!apiRequests.some(request=>request.messages.some(message=>message.role==='system' && message.content.includes('A 50-file search') && message.content.includes('File presence alone is not completion'))
      && request.tools.some(tool=>tool.function.name==='diskmaster_analyze')))throw Error('Canonical skill or full-index tools missing from the actual chat request');
    await ev('(()=>{document.querySelector(".agent-messages").scrollTop=0;return true})()');
    const liveChat=await send('Page.captureScreenshot',{format:'png'});
    writeFileSync('artifacts/verification/chat-messages.png',Buffer.from(liveChat.data,'base64'));
    console.log('PASS actual native/API chat streams distinct messages across turns and injects the canonical skill with full-index tools using a local fake endpoint');
    if(errors.length)throw Error('Runtime errors: '+JSON.stringify(errors));
    console.log('PASS original full-width graph geometry at three viewport sizes, storage reconciliation and 12px status padding');
  } catch(error) {
    console.log('Failure diagnostic: '+JSON.stringify(await ev('({main:document.querySelector("#workspace-panel")?.innerText,status:document.querySelector("#workspace-main [role=status]")?.innerText,sent:window.fixtureSent?.slice(-8),messages:window.fixtureMessages?.slice(-8)})')));
    throw error;
  } finally {apiFixture?.closeAllConnections?.();apiFixture?.close();ws.close()}
})().catch(e=>{console.error(e.message);process.exitCode=1});
'@ | node -
$code=$LASTEXITCODE
} finally {
  if (!$p.HasExited) {
    if ($p.CloseMainWindow()) {$null=$p.WaitForExit(2500)}
    if (!$p.HasExited) {Stop-Process -Id $p.Id}
  }
}
if ($code -ne 0) { Write-Host "Smoke fixture: $profile" }
exit $code
