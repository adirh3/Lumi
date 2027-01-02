"""Disposable Mac diagnostic control; never part of the developer branch."""
import base64, hashlib, io, json, os, sys, time, subprocess, threading
from pathlib import Path
from PIL import Image
from selenium import webdriver
from selenium.common.exceptions import WebDriverException
from selenium.webdriver.common.by import By
from benchmark import WebRoot,native_wasm

study=sys.argv[1]
root=Path(sys.argv[2]).resolve(strict=True)
entry=json.loads((root/'render-worker-entry.json').read_text(encoding='utf-8-sig'))['entry']
worker=native_wasm((root/entry).parent).name
ordinary=native_wasm(root).name

def sha(data):
    return 'sha256-'+base64.b64encode(hashlib.sha256(data).digest()).decode()

TRIANGLE=r"""
const done=arguments[0],c=document.createElement('canvas');
c.width=768;c.height=600;
document.body.replaceChildren(c);
const off=c.transferControlToOffscreen();
function render(){
  onmessage=({data})=>{
    const log=[], t0=performance.now(), logStep=s=>log.push([s,Math.round(performance.now()-t0)]);
    const gl=data.getContext('webgl2',{depth:true,stencil:true,antialias:false,failIfMajorPerformanceCaveat:true});
    if(!gl){postMessage('no WebGL2');return}
    logStep('context');
    data.addEventListener('webglcontextlost',()=>postMessage(['lost',log]));
    const shader=(mode,text)=>{
      const s=gl.createShader(mode);gl.shaderSource(s,'#version 300 es\nprecision highp float;\n'+text);gl.compileShader(s);
      if(!gl.getShaderParameter(s,gl.COMPILE_STATUS))throw Error(gl.getShaderInfoLog(s));return s;
    }
    const vs=shader(gl.VERTEX_SHADER,'void main(){vec2 p[3]=vec2[3](vec2(-.8,-.8),vec2(.8,-.8),vec2(0,.8));gl_Position=vec4(p[gl_VertexID],0.,1.);}');logStep('vertex');
    const fs=shader(gl.FRAGMENT_SHADER,'out vec4 color;void main(){color=vec4(1.,0.,0.,1.);}');logStep('fragment');
    const p=gl.createProgram();gl.attachShader(p,vs);gl.attachShader(p,fs);gl.linkProgram(p);
    if(!gl.getProgramParameter(p,gl.LINK_STATUS))throw Error(gl.getProgramInfoLog(p));gl.useProgram(p);logStep('link');
    gl.clearColor(0.,.5,1.,1.);gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT|gl.STENCIL_BUFFER_BIT);
    gl.drawArrays(gl.TRIANGLES,0,3);gl.finish();logStep('draw');
    const dest=new Uint8Array(4);
    gl.readPixels(384,300,1,1,gl.RGBA,gl.UNSIGNED_BYTE,dest);logStep('read');
    postMessage({log,color:[...dest],error:gl.getError()});
    let count=0;
    function paint(){
      gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT|gl.STENCIL_BUFFER_BIT);
      gl.viewport(count%120,0,648,600);
      gl.drawArrays(gl.TRIANGLES,0,3);
      if (++count % 10===0)postMessage({count,time:Math.round(performance.now()-t0),lost:gl.isContextLost()});
      if(count<100)requestAnimationFrame(paint);
    }
    requestAnimationFrame(paint);
  };
}
const url=URL.createObjectURL(new Blob([`(${render.toString()})();`],{type:'text/javascript'}));
let w=window.testWorker=new Worker(url);window.tick=[];
w.onmessage=e=>{window.tick.push(e.data);if(window.tick.length===1)done(e.data)};
w.onerror=e=>{window.tick.push('worker: '+e.message);if(window.tick.length===1)done(window.tick[0])};w.postMessage(off,[off]);
"""

TRACE=r"""
function recordGL(gl) {
 const time=()=>Math.round(performance.now()), t=time();
 let step=0,draws=0,calls=0,hadLoss=false,shaders=0;
 const record=(k,detail='')=>{
    if(step++>170)return;
    const text=JSON.stringify([time()-t,k,detail,gl.canvas.width,gl.canvas.height,draws,calls,shaders]);
    fetch('/trace',{method:'POST',body:text}).catch(()=>{});
 };
 record('got context');
 gl.canvas.addEventListener('webglcontextlost',()=>record('lost'));
 for(const k of Object.getOwnPropertyNames(WebGL2RenderingContext.prototype)) {
  const fn=Object.getOwnPropertyDescriptor(WebGL2RenderingContext.prototype,k)?.value;
  if(typeof fn!=='function'||k==='constructor'||k==='isContextLost')continue;
  gl[k]=function(...args){
    const start=time();calls++;
    if(k==='linkProgram'||k==='compileShader')shaders++;
    if(k.startsWith('draw')&&k!=='drawBuffers'){draws++;if(draws===1||draws%100===0)record('draw '+k);}
    const out=fn.apply(this,args);
    if(!hadLoss&&gl.isContextLost()){hadLoss=true;record('detected lost after '+k,time()-start);}
    if(!hadLoss&&time()-start>=65)record('slow '+k,time()-start);
    return out;
  }
 }
 const next=self.requestAnimationFrame.bind(self);let tick=0;
 self.requestAnimationFrame=fn=>next(ts=>{const start=time(),n=++tick;const v=fn(ts);if(n<6||time()-start>120)record('tick '+n,time()-start);return v});
}
"""

class Host(WebRoot):
    request_queue_size=32
    def __init__(self):
        super().__init__(root,isolated=True)
        repl={}
        if study=='trace':
            name=entry.replace('index.html','renderWorkerPlatform.js')
            old=(root/name).read_bytes()
            js=TRACE+old.decode('utf-8-sig').replace('delete this.getContext;', 'delete this.getContext;recordGL(context);')
            repl['/app/'+name]=js.encode()
            inventory=(root/'service-worker-assets.js').read_text('utf-8-sig')
            assert sha(old) in inventory and js.count('recordGL(context)')==1
            repl['/app/service-worker-assets.js']=inventory.replace(sha(old),sha(js.encode())).encode()
        class Requests(self.RequestHandlerClass):
            def do_POST(self):
                if self.path!='/trace':
                    return self.send_error(404)
                rec=json.loads(self.rfile.read(int(self.headers['Content-Length'])))
                print('GPU',str(rec)[:180])
                self.send_response(204);self.end_headers()
            def do_GET(self):
                if self.path=='/preflight':
                    fmt='text/html';buf=b'<!doctype html><html><body style="margin:0"></body></html>'
                elif self.path in repl:
                    fmt='text/javascript';buf=repl[self.path]
                else:
                    return super().do_GET()
                self.send_response(200);self.send_header('Content-Type',fmt);self.send_header('Content-Length',str(len(buf)))
                self.end_headers();self.wfile.write(buf)
        self.RequestHandlerClass=Requests

def sample_gpu():
    processes=subprocess.check_output(['ps','-axo','rss,pid,comm'],text=True).splitlines()
    candidates=[]
    for line in processes:
        if line.endswith('com.apple.WebKit.WebContent'):
            rss,pid,_=line.split(None,2)
            candidates.append((int(rss),pid))
    if not candidates:
        print('No WebContent available')
        return
    rss,pid=max(candidates)
    print('Sample WebContent',pid,rss,time.strftime('%X'))
    out=Path(f'probe-sample-{pid}.log')
    result=subprocess.run(['sample',pid,'1','20','-file',str(out)],text=True,capture_output=True,timeout=30)
    print('sample status',result.returncode,str(result.stderr)[:140])
    if out.exists():
        text=out.read_text(errors='replace').split('Binary Images:')[0]
        out.write_text(text)

def frame(driver,label,expected):
    print('Begin',label,'at',time.strftime('%X'))
    start=time.monotonic()
    driver.execute_script("""
    const add=(...msg)=>{const a=JSON.parse(sessionStorage.events||'[]');a.push([Math.round(performance.now()),...msg]);sessionStorage.events=JSON.stringify(a.slice(-6))};
    for(const e of ['lumi-render-worker-canvas','lumi-render-worker-error','lumi-render-worker-context-lost','pagehide']) window.addEventListener(e, a=>add(e,a.detail));
    const prev=console.error;console.error=(...args)=>{if(!/^\\s*\\d+\\s/.test(args[0]))add('error',String(args[0]).slice(0,100));prev.apply(console,args)};
    """)
    old=None
    timer=None
    while time.monotonic()-start<110:
        try:
            state=driver.execute_script("""
            const rt=window.getDotnetRuntime?.(0), c=document.querySelector('canvas.avalonia-canvas');
            return {ready:!!document.querySelector('.splash-close'),canvas:c&&[c.width,c.height],
                failed:!!document.querySelector('#lumi-recovery[open],#startup-retry:not([hidden])'),
                threads:rt?.runtimeBuildInfo.wasmEnableThreads,shared:typeof window.SharedArrayBuffer==='function'&&rt?.Module?.HEAPU8.buffer instanceof window.SharedArrayBuffer,
                image:rt?.getConfig().resources.wasmNative[0].name,events:sessionStorage.events,
                recovered:!!sessionStorage.getItem('lumi.pwa.graphics-recovery.v1'), query:location.search};
            """)
            if old!=state:
                print('State',label,round(time.monotonic()-start,2),state)
                old=state
            if not timer and label in ('first','preordinary') and state['canvas']:
                timer=threading.Timer(8,sample_gpu)
                timer.daemon=True
                timer.start()
            if state['failed'] or state['recovered'] or expected==worker and state['query']:return False
            if state['ready'] and state['canvas']:
                if not(state['image']==expected and state['threads']==state['shared']==(expected==worker)):return False
                png=driver.find_element(By.CSS_SELECTOR,'canvas.avalonia-canvas').screenshot_as_png
                low,high=Image.open(io.BytesIO(png)).convert('L').getextrema()
                Path('probe-'+label+'.png').write_bytes(png)
                if high-low>=60:
                    if driver.execute_script("return !!sessionStorage.getItem('lumi.pwa.graphics-recovery.v1')||!document.querySelector('.splash-close')"):
                        return False
                    print('Accepted pixels',label,low,high)
                    return True
        except WebDriverException as err:
            print('WebDriver',str(err)[:180]);return False
        time.sleep(.5)
    return False

with Host() as server,webdriver.Safari() as driver:
    driver.set_page_load_timeout(120)
    driver.set_script_timeout(70)
    origin=f'http://127.0.0.1:{server.server_port}'
    print('Safari',driver.capabilities['browserVersion'],study)
    if study=='ordinary':
        driver.get(origin+'/app/?renderer=copy-free')
        print('Cold ordinary',frame(driver,'preordinary',ordinary))
    if study in ('repeated','dom','canvas'):
        driver.get(origin+'/preflight')
        driver.execute_script("""document.body.innerHTML='<div style="color:white;background:#248;font-size:64px;width:440px;height:250px">HTML control</div>'""")
        time.sleep(.5)
        png=driver.get_screenshot_as_png()
        Path('probe-html.png').write_bytes(png)
        im=Image.open(io.BytesIO(png)).convert('RGB')
        print('HTML control',im.size,im.getpixel((55,125)),im.getextrema())
        result=driver.execute_async_script(TRIANGLE)
        print('Minimal WebGL2 result',result)
        if study=='repeated':
            timer=threading.Timer(6,sample_gpu)
            timer.daemon=True
            timer.start()
        for i in range(3 if study=='repeated' else 2):
            time.sleep([.5,3,14][i])
            print('Progress',driver.execute_script('return window.tick.slice(-2)'))
            for kind in ('viewport','canvas'):
                png=driver.get_screenshot_as_png() if kind=='viewport' else driver.find_element(By.TAG_NAME,'canvas').screenshot_as_png
                Path(f'probe-triangle-{kind}-{i}.png').write_bytes(png)
                im=Image.open(io.BytesIO(png)).convert('RGB')
                print('Triangle pixels',kind,i,im.getpixel((50,50)),im.getpixel((384,300)))
        if study=='repeated':
            assert im.getpixel((384,300))[1]<80 and driver.execute_script('return window.tick.at(-1).count')==100
            sys.exit(0)
    print('Page size',driver.execute_script('return [innerWidth,innerHeight,devicePixelRatio]'))
    driver.get(origin+'/app/'+entry)
    assert frame(driver,'first',worker)
    driver.refresh()
    assert frame(driver,'reload',worker)
    driver.get(origin+'/app/?renderer=copy-free')
    assert frame(driver,'ordinary',ordinary)
