"""Scratch measurements on the unmodified, unpaired PWA. No application changes."""
import sys, time, json, io
from pathlib import Path
from check_worker import WebRoot, native_wasm, webdriver, Image
from selenium.webdriver.common.by import By
from selenium.webdriver.support.ui import WebDriverWait
from selenium.common.exceptions import TimeoutException, WebDriverException

browser=sys.argv[1]
root=Path(sys.argv[2]).resolve(strict=True)
entry=json.loads((root/'render-worker-entry.json').read_text(encoding='utf-8-sig'))['entry']
worker=native_wasm((root/entry).parent).name
ordinary=native_wasm(root).name
print('Images',worker,ordinary)

GL=r"""
const done=arguments[0];
function probe(){
 const out=[];
 for(const caveat of [true,false]){
   let reason;
   const c=new OffscreenCanvas(8,8);
   c.addEventListener('webglcontextcreationerror',e=>reason=e.statusMessage);
   const gl=c.getContext('webgl2',{alpha:true,depth:true,stencil:true,antialias:false,premultipliedAlpha:true,preserveDrawingBuffer:false,failIfMajorPerformanceCaveat:caveat});
   out.push({caveat,gl:!!gl,renderer:gl?.getParameter(gl.RENDERER),reason:reason?.slice(0,420)});
 }
 return out;
}
const url=URL.createObjectURL(new Blob([`postMessage((${probe.toString()})())`],{type:'text/javascript'}));
const w=new Worker(url);
w.onerror=e=>done(e.message);
w.onmessage=e=>{done({offscreen:e.data,isolated:window.crossOriginIsolated,wait:typeof window.Atomics.waitAsync});w.terminate();URL.revokeObjectURL(url);};
"""

EVENTS=r"""
sessionStorage.removeItem('trace');
function note(...a) {
 const l=JSON.parse(sessionStorage.getItem('trace')||'[]');
 l.push([Math.round(performance.now()),...a.map(s=>String(s).split('\n')[0].slice(0,255))]);
 sessionStorage.setItem('trace',JSON.stringify(l.slice(-8)));
}
for(const k of ['error','warn']){const fn=window.console[k];window.console[k]=function(...a){note(k,...a);fn.apply(window.console,a)}}
for(const k of ['lumi-render-worker-canvas','lumi-render-worker-error','lumi-render-worker-context-lost','error','unhandledrejection','pagehide'])
 window.addEventListener(k,e=>note(k,e.message||e.detail||e.reason||''));
"""
STATE=r"""
const c=document.querySelector('canvas.avalonia-canvas'),r=c?.getBoundingClientRect(),rt=window.getDotnetRuntime?.(0),s=document.querySelector('.lumi-splash');
return {route:location.pathname,query:location.search,isolated:window.crossOriginIsolated,ready:!!document.querySelector('.splash-close'),
 retry:!!document.querySelector('#startup-retry:not([hidden])'),splashVisibility:s&&getComputedStyle(s).display,
 recovery:!!document.querySelector('#lumi-recovery[open]'),image:rt?.getConfig().resources.wasmNative[0].name,
 threads:rt?.runtimeBuildInfo.wasmEnableThreads,shared:typeof window.SharedArrayBuffer==='function'&&rt?.Module?.HEAPU8.buffer instanceof window.SharedArrayBuffer,
 dims:c&&[c.width,c.height],rect:r&&[r.x,r.y,r.right,r.bottom],viewport:[innerWidth,innerHeight,devicePixelRatio],focus:document.hasFocus(),visible:document.visibilityState,
 mid:document.elementFromPoint(innerWidth/2,innerHeight/2)?.className,events:sessionStorage.trace};
"""
SNAP=r"""
const c=document.querySelector('canvas.avalonia-canvas'),d=document.createElement('canvas');
if(!c)return null;
d.width=c.width;d.height=c.height;
const ctx=d.getContext('2d');
ctx.drawImage(c,0,0);
const img=ctx.getImageData(0,0,d.width,d.height).data;
let lo=255,hi=0,n=0;
for(let i=0;i<img.length;i+=4)if(img[i+3]){const l=(299*img[i]+587*img[i+1]+114*img[i+2])/1000;n++;lo=Math.min(lo,l);hi=Math.max(hi,l)}
return [lo,hi,n];
"""
def show(label,data):
    with Image.open(io.BytesIO(data)) as im:
        low,high=im.convert('L').getextrema()
        print(label,im.size,len(data),im.getextrema(),'gray',low,high)
        return high-low>=60

def inspect(driver,url,threaded):
    t=time.monotonic()
    driver.get(url)
    print('navigation',round(time.monotonic()-t,2))
    driver.execute_script(EVENTS)
    try:
        WebDriverWait(driver,95).until(lambda d:d.execute_script("return !!document.querySelector('.splash-close,#startup-retry:not([hidden]),#lumi-recovery[open]')"))
    except TimeoutException:
        print('Startup timeout',driver.execute_script(STATE))
        raise
    state=driver.execute_script(STATE)
    print('rendered',round(time.monotonic()-t,2),state)
    if not state['ready'] or state['recovery'] or state['retry']:return False
    if state['threads']!=threaded or state['shared']!=threaded or state['image']!=(worker if threaded else ordinary):return False
    valid=False
    for attempt in range(3):
        if attempt==1:time.sleep(2)
        if attempt==2:
            driver.set_window_size(880,780)
            time.sleep(2)
        print('attempt',attempt,'time',round(time.monotonic()-t,1))
        try:
            valid=show('viewport',driver.get_screenshot_as_png())
            show('element',driver.find_element(By.CSS_SELECTOR,'canvas.avalonia-canvas').screenshot_as_png)
            print('direct readback',driver.execute_script(SNAP))
        except WebDriverException as exc:
            print('snapshot problem',str(exc)[:240])
        if valid:break
        print(driver.execute_script(STATE))
    return valid

def go(options):
    session=webdriver.Firefox(options=options) if options else webdriver.Safari()
    with session as driver:
        print('real driver',browser,driver.capabilities['browserVersion'])
        driver.set_page_load_timeout(120)
        driver.set_script_timeout(20)
        driver.get(url+'app.css')
        try:print('WebGL:',driver.execute_async_script(GL))
        except WebDriverException as exc:print('GL probe',str(exc)[:300])
        result=inspect(driver,url+(entry if browser=='safari' else ''),True)
        if browser=='safari' or result:
            print('Explicit ordinary',inspect(driver,url+'?renderer=copy-free',False))
        return result

def sample(driver,label,expected):
    start=time.monotonic()
    try:
        driver.execute_script(EVENTS)
    except WebDriverException as e:
        print('events',str(e)[:150])
    WebDriverWait(driver,120).until(lambda d:d.execute_script("return !!document.querySelector('.splash-close,#startup-retry:not([hidden]),#lumi-recovery[open]')"))
    print(label,'reported',round(time.monotonic()-start,1))
    first=None
    success=False
    for attempt in range(8):
        try:
            state=driver.execute_script(STATE)
            if attempt < 2 or attempt==7 or state.get('query'):
                print(label,attempt,round(time.monotonic()-start,1),state)
            if state['route'].startswith('/app/') and state['ready']:
                data=driver.get_screenshot_as_png()
                pixels=show(label+' viewport',data)
                after=driver.execute_script(STATE)
                if after!=state:print('state changed across shot',after)
                if attempt in (0,1,4,10) or pixels and not success:
                    Path('probe-'+label+'-'+str(attempt)+'.png').write_bytes(data)
                match=state['image']==expected and state['threads']==(expected==worker) and state['shared']==(expected==worker)
                if match and pixels and after['ready'] and after['image']==expected:
                    success=True
                    if first is None:first=attempt
                if first is not None and attempt>=first+2:break
        except WebDriverException as ex:
            print(label,attempt,'driver issue',str(ex)[:155])
        time.sleep(1.5)
    print(label,'result',success)
    return success

with WebRoot(root,isolated=True) as host:
    url=f'http://127.0.0.1:{host.server_port}/app/'
    if browser=='safari':
        with webdriver.Safari() as driver:
            driver.set_page_load_timeout(120)
            print('Safari',driver.capabilities.get('browserVersion'))
            if int(sys.argv[3]): driver.set_window_size(int(sys.argv[3]),850)
            driver.get(url+entry)
            a=sample(driver,'initial',worker)
            driver.refresh()
            b=sample(driver,'refresh',worker)
            driver.get(url+'?renderer=copy-free')
            c=sample(driver,'ordinary',ordinary)
            if not (a and b and c):raise RuntimeError('Not all three real captures were valid')
    elif browser=='firefox':
        import check_worker as cw
        original=cw.webdriver.FirefoxOptions
        class Temp(original):
            def set_preference(self,key,value):
                if key=='webgl.forbid-software':
                    return super().set_preference('webgl.force-enabled',True)
                return super().set_preference(key,value)
        cw.webdriver.FirefoxOptions=Temp
        cw.check('firefox',root)
