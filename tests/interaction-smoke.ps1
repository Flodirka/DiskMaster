param([string]$Package = 'publish')

$ErrorActionPreference = 'Stop'
$profile = Join-Path ([IO.Path]::GetTempPath()) ('DiskMaster-interactions-' + [guid]::NewGuid())
$application = Join-Path $profile 'app'
$data = Join-Path $profile 'data'
$files = Join-Path $PSScriptRoot ('../artifacts/verification/interaction-files-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path (Join-Path $files 'nested') -Force
Set-Content -LiteralPath (Join-Path $files 'nested/inside.txt') -Value 'Nested fixture'
Copy-Item -LiteralPath (Resolve-Path $Package).Path -Destination $application -Recurse
$runtimePath = Join-Path $application 'DiskMaster.runtimeconfig.json'
$runtime = Get-Content -LiteralPath $runtimePath -Raw | ConvertFrom-Json -AsHashtable
$runtime.runtimeOptions.configProperties['DiskMaster.DataDirectory'] = $data
$runtime | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $runtimePath
$env:RCLONE_CONFIG = Join-Path $profile 'rclone.conf'
Set-Content -LiteralPath $env:RCLONE_CONFIG -Value ''
dotnet tests/bin/Release/net9.0-windows/Tests.dll --ui-cleanup-fixture $data $files
if ($LASTEXITCODE -ne 0) { throw 'Fixture creation failed.' }
$env:DISKMASTER_INTERACTION_DATA = $data
$env:DISKMASTER_INTERACTION_FILES = [IO.Path]::GetFullPath($files)
@'
import gzip,json,pathlib,sqlite3,sys
c=sqlite3.connect(pathlib.Path(sys.argv[1])/'reports.sqlite')
id,payload=c.execute("select id,payload from reports where kind='current:agent-plan'").fetchone()
p=json.loads(gzip.decompress(payload));a=p['Evidence']['Actions'][0]
a.update(Type='review',Procedure='Open the fixture output and decide whether it is retained.',Completion='Record the retention decision.')
c.execute('update reports set payload=? where id=?',(gzip.compress(json.dumps(p).encode()),id));c.commit()
'@ | python - $data
if ($LASTEXITCODE -ne 0) { throw 'Manual plan fixture failed.' }
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start()
$env:DISKMASTER_INTERACTION_PORT = $listener.LocalEndpoint.Port
$listener.Stop()
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=' + $env:DISKMASTER_INTERACTION_PORT
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $application 'DiskMaster.exe'))
$start.UseShellExecute = $false
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$p = [Diagnostics.Process]::Start($start)
try {
@'
const {readFileSync,writeFileSync,appendFileSync}=require('node:fs');
const {join}=require('node:path');
const http=require('node:http');
const sleep=ms=>new Promise(resolve=>setTimeout(resolve,ms));
async function until(test,label){const start=Date.now();while(Date.now()-start<20000){const value=await test();if(value)return value;await sleep(30)}throw Error('Timeout: '+label)}
const requests=[];let hold=false;
const api=http.createServer((request,response)=>{let body='';request.on('data',part=>body+=part);request.on('end',()=>{
  const input=JSON.parse(body);requests.push(input);
  if(!input.stream){response.writeHead(200,{'Content-Type':'application/json'});response.end(JSON.stringify({choices:[{message:{role:'assistant',tool_calls:[{id:'connected',type:'function',function:{name:'diskmaster_connection_test',arguments:'{}'}}]}}]}));return}
  if(hold)return;
  response.writeHead(200,{'Content-Type':'text/event-stream'});response.end('data: '+JSON.stringify({choices:[{delta:{content:'Fixture answer.'}}]})+'\n\ndata: [DONE]\n\n');
})});
async function targets(){return await new Promise((resolve,reject)=>{http.get({hostname:'127.0.0.1',port:process.env.DISKMASTER_INTERACTION_PORT,path:'/json/list'},r=>{let text='';r.on('data',p=>text+=p);r.on('end',()=>resolve(JSON.parse(text)))}).on('error',()=>resolve([]))})}
(async()=>{
  await new Promise(resolve=>api.listen(0,'127.0.0.1',resolve));
  const target=await until(async()=>(await targets()).find(t=>t.url.includes('diskmaster.local/index.html')),'native app');
  const ws=new WebSocket(target.webSocketDebuggerUrl);const pending=new Map();let id=0;
  ws.onmessage=({data})=>{const message=JSON.parse(data);if(pending.has(message.id)){pending.get(message.id)(message);pending.delete(message.id)}};
  await new Promise((resolve,reject)=>{ws.onopen=resolve;ws.onerror=reject});
  const cdp=(method,params={})=>new Promise((resolve,reject)=>{const next=++id;pending.set(next,m=>m.error?reject(Error(JSON.stringify(m.error))):resolve(m.result));ws.send(JSON.stringify({id:next,method,params}))});
  const ev=async expression=>{const result=await cdp('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});if(result.exceptionDetails)throw Error(result.exceptionDetails.exception?.description||result.exceptionDetails.text);return result.result.value};
  const wait=(expression,label)=>until(()=>ev(expression),label);
  const click=selector=>ev(`document.querySelector(${JSON.stringify(selector)}).click()`);
  const clickText=(selector,text)=>wait(`(()=>{const b=[...document.querySelectorAll(${JSON.stringify(selector)})].find(b=>b.textContent.trim()===${JSON.stringify(text)}&&!b.disabled);if(!b)return false;b.click();return true})()`,text);
  const post=message=>ev(`window.chrome.webview.postMessage(${JSON.stringify(message)})`);
  const type=async text=>ev(`(()=>{const t=document.querySelector('#agent-chat-dock textarea');Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(t,${JSON.stringify(text)});t.dispatchEvent(new Event('input',{bubbles:true}));return true})()`);
  const escape=()=>cdp('Input.dispatchKeyEvent',{type:'keyDown',key:'Escape',code:'Escape',windowsVirtualKeyCode:27});
  try {
    await wait(`document.querySelector('#workspace-panel')?.innerText.includes('retain.txt') && !document.querySelector('[aria-label=Refresh]').disabled`,'initial Files listing');
    await ev(`(()=>{window.fixtureSent=[];window.fixtureEvents=[];window.forceScanBeforeRead=false;const post=window.chrome.webview.postMessage.bind(window.chrome.webview);window.chrome.webview.postMessage=m=>{window.fixtureSent.push(m);if(window.forceScanBeforeRead&&['browse','library'].includes(m.type)){window.forceScanBeforeRead=false;post({type:'scan',ids:['rclone:missing-interaction-fixture']})}post(m)};window.chrome.webview.addEventListener('message',({data})=>window.fixtureEvents.push(data));return true})()`);
    await click('button[aria-controls="agent-chat-dock"]');
    const connect=async model=>{
      await post({type:'agentChatTest',baseUrl:'http://127.0.0.1:'+api.address().port+'/v1',model,apiKey:''});
      await wait(`[...document.querySelectorAll('.agent-model-option')].some(b=>b.textContent.trim()===${JSON.stringify(model)})`,'fixture model available');
      if(!await ev(`document.querySelector('.agent-model-trigger').getAttribute('aria-expanded')==='true'`))await click('.agent-model-trigger');
      await clickText('.agent-model-option',model);
    };
    await connect('fixture-model-a');
    await type('Existing fixture conversation.');await click('#agent-chat-dock [aria-label="Send message"]');
    await wait(`document.querySelector('.agent-messages')?.innerText.includes('Fixture answer.')&&!document.querySelector('#agent-chat-dock [aria-label=Stop]')`,'initial conversation');
    await click('#agent-chat-dock [aria-label="Close chat"]');
    const before=requests.filter(r=>r.stream).length;
    await click('[aria-label="Request cleanup or reorganization"]');await clickText('dialog[open] .agent-mode-picker button','Cleanup plan');
    await sleep(400);
    if(requests.filter(r=>r.stream).length!==before)throw Error('Plan request was submitted before the user pressed Send');
    const draft=await ev(`document.querySelector('#agent-chat-dock textarea').value`);
    if(!draft.includes('prepare a cleanup plan'))throw Error('Plan request is not an editable composer draft');
    await connect('fixture-model-b');
    if(await ev(`document.querySelector('#agent-chat-dock textarea').value`)!==draft)throw Error('Changing the model lost the pending plan request');
    if(requests.filter(r=>r.stream).length!==before)throw Error('Selecting a model submitted the draft');
    console.log('PASS plan requests stay editable and unsent; changing models preserves the draft');
    await click('.agent-model-trigger');await escape();
    await wait(`getComputedStyle(document.querySelector('.agent-model-menu')).display==='none'&&!document.querySelector('#agent-chat-dock').hidden`,'Escape closes the model menu only');
    await click('.agent-model-trigger');
    await ev(`document.querySelector('.agent-owner')?.dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))`);
    // A new conversation can have no owner yet; click the panel heading in that case.
    await ev(`document.querySelector('.agent-panel-head').dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))`);
    await wait(`getComputedStyle(document.querySelector('.agent-model-menu')).display==='none'`,'outside pointer dismisses model menu');
    hold=true;await click('.agent-model-trigger');await click('#agent-chat-dock [aria-label="Send message"]');
    await wait(`!!document.querySelector('#agent-chat-dock [aria-label=Stop]')&&document.querySelector('.agent-model-menu').hidden`,'sending closes menu while request runs');
    await until(()=>requests.filter(r=>r.stream).length>before,'explicit request reaches the fixture provider');
    const last=requests.filter(r=>r.stream).at(-1);
    if(last.model!=='fixture-model-b'||!last.messages.some(m=>m.role==='system'&&m.content.includes('This request asks for a space plan')))throw Error('Explicit Send lost the selected model or cleanup context');
    await click('#tab-placement');
    if(await ev(`document.querySelector('#workspace-panel').innerText.includes('Review plan and index')`))throw Error('Redundant plan review button remains');
    await click('[aria-label=Refresh]');
    await click('#agent-chat-dock [aria-label="Close chat"]');
    await wait(`document.querySelector('#agent-chat-dock').hidden`,'chat closes during refresh and active request');
    await click('button[aria-controls="agent-chat-dock"]');
    await click('#agent-chat-dock [aria-label=Stop]');
    await wait(`!document.querySelector('#agent-chat-dock [aria-label=Stop]')`,'active request cancels');
    await wait(`window.fixtureEvents.some(e=>e.type==='agentPlan'&&e.checkedAt)`,'global Refresh updates the open plan');
    await click('#agent-chat-dock [aria-label="Close chat"]');
    console.log('PASS model menu dismisses; chat closes and cancels during Refresh; Refresh checks the open plan');
    await wait(`!document.querySelector('[aria-label=Refresh]').disabled`,'refresh finished');
    await click('#tab-files');
    await wait(`document.querySelector('#workspace-panel').innerText.includes('nested')`,'Files restored');
    await ev('window.forceScanBeforeRead=true');
    await clickText('#workspace-panel button','nested');
    await wait(`document.querySelector('#workspace-panel').innerText.includes('inside.txt')&&!document.querySelector('#workspace-panel').innerText.includes('Reading the index')`,'Files request recovers after scan cancellation with unchanged revision');
    if(!await ev(`window.fixtureEvents.some(e=>e.type==='fileQuery'&&e.cancelled)`))throw Error('The cancellation regression did not exercise a canceled Files request');
    console.log('PASS Files query receives cancellation and retries after refresh without a catalog revision change');
    const screenshot=await cdp('Page.captureScreenshot',{format:'png'});writeFileSync('artifacts/verification/files-interactions.png',Buffer.from(screenshot.data,'base64'));
  } catch(error) {
    console.log('Diagnostic: '+JSON.stringify(await ev(`({main:document.querySelector('#workspace-panel')?.innerText,chat:document.querySelector('#agent-chat-dock')?.innerText,sent:window.fixtureSent?.slice(-8),events:window.fixtureEvents?.slice(-8).map(e=>({type:e.type,text:e.text,cancelled:e.cancelled,checkedAt:e.checkedAt}))})`)));
    throw error;
  } finally {ws.close();api.closeAllConnections();api.close()}
})().catch(error=>{console.error(error.message);api.closeAllConnections();api.close();process.exitCode=1});
'@ | node -
$code=$LASTEXITCODE
} finally {
    if (!$p.HasExited) {
        if ($p.CloseMainWindow()) { $null=$p.WaitForExit(2500) }
        if (!$p.HasExited) { Stop-Process -Id $p.Id }
    }
}
if ($code -ne 0) { Write-Output "Interaction fixture: $profile" }
exit $code
