using System.Text.Json.Nodes;
using Lumi.Services;
using Lumi.Services.Acp;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// A local ACP agent for tests. It repeats what it is sent, or runs the JavaScript a prompt carries between
/// <c>js{</c> and <c>}js</c>, so each test says what its agent does.
/// </summary>
internal static class AcpPeer
{
    public static string Node
    {
        get
        {
            Skip.If(CopilotExtensionLaunchProvider.NodePath is null, "Node is needed for the local ACP agent.");
            return CopilotExtensionLaunchProvider.NodePath!;
        }
    }

    /// <param name="behavior">
    /// <c>new-only</c> keeps no sessions, <c>load-only</c> resumes with session/load, which repeats what was said, <c>stale</c> can only load a session it can also resume, <c>lost</c> has
    /// none, <c>reject-open</c> and <c>reject-effort</c> refuse with a sign-in error, <c>deaf</c> ignores a stop,
    /// <c>slow</c> takes a while to open one, <c>unreviewed</c> has no reviewer, <c>grows</c> has another model in a session it opens again,
    /// <c>usage</c> reports its context and cost when opening and changing models, <c>before-sign-in-*</c> only before Notes is connected,
    /// <c>blocked-subagent</c> stops reading a sub-agent's first prompt part way through,
    /// <c>lags</c> repeats each change of its options only behind the answer to the next one, as Antigravity can, <c>tells</c> has a request for
    /// steering it, tells of work that goes on by itself and takes instructions in ACP's own field, as Claude Code does.
    /// </param>
    /// <param name="strict">It has a setting, fixed when it starts, to ask about everything. This is called for each start with it.</param>
    public static AcpAgentService Service(string? behavior = null, TimeSpan? patience = null, bool steers = true, string? askMode = "ask",
        long agentsFileLimit = long.MaxValue, Action? strict = null, IAgentService? connectorHost = null) =>
        new(Node, behavior is null ? ["-e", Script] : ["-e", Script, behavior])
        {
            Name = "Local", Capabilities = new() { CanSteer = steers, AsksBeforeReading = strict is not null }, AskMode = askMode, ReviewMode = "review", ConnectorHost = connectorHost,
            AskAboutEverything = strict is null ? null : () => { strict(); return ["strict"]; },
            ReadTool = static (name, input) => name != "sh" ? null
                : new(AcpToolCall.Shell, new() { ["command"] = AcpToolCall.Text(input["command"]), ["mode"] = "async" }),
            ToolPatience = patience ?? TimeSpan.FromSeconds(30), Quiet = TimeSpan.FromMilliseconds(100), AgentsFileLimit = agentsFileLimit, NoteArgument = "note",
            ClientCapabilities = static () => new() { ["tasks"] = true },
            DescribeSession = static (_, instructions, _) => new JsonObject { ["instructions"] = instructions }
        };

    public const string Script = """
        const out = fields => console.log(JSON.stringify({jsonrpc:'2.0',...fields}));
        const behavior = process.argv[1], asked = new Map(), ends = new Set(), queue = [], state = {model:'flash', effort:'low', mode:'free'};
        let setup, active, waiting, cancel, repeat, count = 0, step = 0;
        const levels = () => ({flash:['low','high','xhigh'],pro:['medium','xhigh'],nova:['low','medium']})[state.model];
        const configOptions = () => [
          {id:'model',category:'model',type:'select',currentValue:state.model,options:['Flash',...(behavior==='picky'?['Gone']:[]),'Pro',...(behavior==='grows'&&setup.method==='session/resume'?['Nova']:[])]
            .map(name=>({value:name.toLowerCase(),name}))},
          {id:'budget',category:'thought_level',type:'select',currentValue:state.effort,options:levels().map(value=>({value,name:value==='xhigh'?'Extra':value}))}];
        const update = update => out({method:'session/update',params:{sessionId:'original',update}});
        const speak = (sessionUpdate, text) => update({sessionUpdate,messageId:'step-'+step,content:{type:'text',text}});
        const say = text => speak('agent_message_chunk',text), think = text => speak('agent_thought_chunk',text);
        // The last words of a step. What is said next is another message.
        const conclude = text => { say(text); update({sessionUpdate:'usage_update',used:1,size:9}); step++; };
        // Starts a command that goes on after the turn, until the agent is stopped or what this returns is called, which tells whether it still ran.
        const daemon = command => { const toolCallId='d'+count++;
          update({sessionUpdate:'tool_call',status:'in_progress',toolCallId,name:'sh',kind:'execute',title:command,rawInput:{command}});
          const end = (text, status='completed') => { const ran = ends.delete(end);
            if(ran) update({sessionUpdate:'tool_call_update',toolCallId,status,content:[{type:'content',content:{type:'text',text}}]}); return ran; };
          ends.add(end); return end; };
        // The same, from an agent that tells of its tasks: the call is over at once.
        const task = command => { const toolCallId='t'+count++, asyncTaskId='bg-'+toolCallId;
          update({sessionUpdate:'tool_call',status:'pending',toolCallId,name:'sh',kind:'execute',title:command,rawInput:{command}});
          update({sessionUpdate:'async_task_spawned',asyncTaskId,taskType:'shell',toolCallId});
          update({sessionUpdate:'tool_call_update',toolCallId,status:'completed',content:[]});
          const end = (summary, state='completed') => { if(tasks.delete(asyncTaskId)) update({sessionUpdate:'async_task_state_update',asyncTaskId,state,summary}); };
          tasks.set(asyncTaskId,end); return end; };
        // Work it starts by itself.
        const alone = async work => { const asyncTaskId='autonomous-turn-'+count++;
          update({sessionUpdate:'async_task_spawned',asyncTaskId,taskType:'turn'}); await work();
          update({sessionUpdate:'async_task_state_update',asyncTaskId,state:'completed'}); };
        const tasks = new Map(), steers = [];
        // Waits for a steering request, and takes it in or is done just then.
        const steered = takes => new Promise(done => steers.push(({id,text}) => { done(text); setTimeout(() => out({id,result:{outcome:takes?'injected':'promptRequired'}}), takes?0:50); }));
        const sleep = ms => new Promise(done => setTimeout(done, ms));
        // Asks permission for a call: 'ok', 'no' or 'cancelled'.
        const ask = toolCall => new Promise(done => { const id='q'+count++; asked.set(id,done);
          out({id,method:'session/request_permission',params:{sessionId:'original',toolCall:{toolCallId:id,status:'pending',...toolCall},
            options:[{kind:'allow_once',optionId:'ok'},{kind:'reject_once',optionId:'no'}]}}); }).then(r => r.outcome.optionId ?? 'cancelled');
        const mcp = async (method, params={}, name='lumi') => { const server=setup.mcpServers.find(s=>s.name===name);
          const reply = await (await fetch(server.url,{method:'POST',headers:{Authorization:server.headers[0].value,'Content-Type':'application/json'},
            body:JSON.stringify({jsonrpc:'2.0',id:++count,method,params})})).json();
          if(reply.error) throw Error(reply.error.message); return reply.result; };
        // What each server offered when the session opened, which is the only time this agent looks.
        let offered = {};
        const tools = async (server='lumi') => (await mcp('tools/list',{},server)).tools.map(t=>t.name);
        // Calls one of Lumi's tools, or a connector's, the way an agent does: announced, permitted, called, reported.
        const call = async (name, args={}, server='lumi') => { const c={toolCallId:'c'+count++,name:`mcp_${server}_${name}`,title:'Run '+name,rawInput:args};
          update({sessionUpdate:'tool_call',status:'pending',...c}); if(await ask(c)!=='ok') return 'refused';
          const r=await mcp('tools/call',{name,arguments:args},server);
          update({sessionUpdate:'tool_call_update',toolCallId:c.toolCallId,status:r.isError?'failed':'completed',content:r.content.map(content=>({type:'content',content}))});
          return (r.isError?'failed: ':'')+r.content.map(b=>b.text??b.type).join('|'); };
        // Takes the next message into the current work: the prompt before it is answered at once.
        const next = () => new Promise(done => { const take=p=>{ out({id:active,result:{stopReason:'end_turn'}}); active=p.id; done(p.text); };
          queue.length ? take(queue.shift()) : waiting=take; });
        async function run(p) {
          active=p.id; let result={stopReason:'end_turn',usage:{inputTokens:10,outputTokens:5,cachedReadTokens:2}}, error;
          const code=/js\{([\s\S]*)\}js/.exec(p.text)?.[1];
          const work = code ? new (async()=>{}).constructor('say','think','sleep','ask','call','next','tools','mcp','update','setup','state','conclude','daemon','configOptions','offered','task','alone','steered',code)
            (say,think,sleep,ask,call,next,tools,mcp,update,setup,state,conclude,daemon,configOptions,offered,task,alone,steered) : say(p.text);
          try { result = await Promise.race([work,new Promise((_,no)=>cancel=()=>no('stop'))]) ?? result; }
          catch(e) { e==='stop' ? result={stopReason:'cancelled'} : error={code:-32603,message:e.message}; }
          out(error?{id:active,error}:{id:active,result}); active=undefined; if(queue.length) run(queue.shift());
        }
        require('node:readline').createInterface({input:process.stdin}).on('line', async line => {
          const {id,method,params:p,result}=JSON.parse(line);
          if(method==='initialize') out({id,result:{protocolVersion:1,
            ...(behavior==='tells'?{_meta:{steering:{supported:true},jetbrains:{air:{capabilities:p.clientCapabilities.tasks?['asyncTasks']:[]}}}}:{}),
            agentCapabilities:{mcpCapabilities:{http:true},
            ...(behavior==='new-only'?{}:behavior==='load-only'?{loadSession:true,promptCapabilities:{image:true}}
              :{sessionCapabilities:{resume:{},...(behavior==='tells'?{systemPrompt:{}}:{})},loadSession:/^(stale|lost)$/.test(behavior)})}}});
          if(method==='_session/steering') steers.shift()({id,text:p.prompt[0].text});
          if(method==='_session/async_task/stop') { tasks.get(p.asyncTaskId)(undefined,'stopped'); out({id,result:{}}); }
          if(method==='session/resume'&&/^(stale|lost)$/.test(behavior)) return out({id,error:{code:-32603,message:'cannot read the session'}});
          if(method==='session/load'&&behavior==='lost') return out({id,error:{code:-32002,message:'session not found'}});
          if(/^session\/(new|resume|load)$/.test(method)) {
            if(behavior==='reject-open') return out({id,error:{code:-32000,message:'sign in again'}});
            if(method==='session/load') update({sessionUpdate:'agent_message_chunk',content:{type:'text',text:'Said before.'}});
            if(behavior==='usage' || method==='session/load') {
              update({sessionUpdate:'usage_update',used:1,size:100});
              update({sessionUpdate:'usage_update',used:method==='session/new'?10:20,size:100,cost:{amount:0.045,currency:'USD'}});
              out({method:'session/update',params:{sessionId:'another',update:{sessionUpdate:'usage_update',used:99,size:100}}});
            }
            if(behavior?.startsWith('before-sign-in-') && !p.mcpServers.some(server=>server.name==='Notes'))
              update({sessionUpdate:'usage_update',used:12,size:100,cost:behavior==='before-sign-in-cost'?{amount:0,currency:'credits'}:null});
            setup={method,strict:process.argv.includes('strict'),...p};
            for(const {name} of setup.mcpServers) offered[name]=await tools(name);
            if(behavior==='blocked-subagent' && !offered.lumi.includes('task')) process.stdin.on('data', part => {
              if(!part.includes('session/prompt')) return;
              process.stdin.pause(); say('Paused.'); setTimeout(() => process.exit(1), 15000);
            });
            setTimeout(() => out({id,result:{sessionId:'original',configOptions:configOptions(),
              modes:{currentModeId:state.mode,availableModes:(behavior==='unreviewed'?['free','ask']:['free','ask','review']).map(id=>({id,name:id}))}}}), behavior==='slow'?400:0);
          }
          if(method==='session/set_mode') { state.mode=p.modeId; out({id,result:{}}); }
          if(method==='session/set_config_option') {
            if(behavior==='reject-effort'&&p.configId==='budget') return out({id,error:{code:-32000,message:'sign in again'}});
            if(p.value==='gone') return out({id,error:{code:-32602,message:'no such model'}});
            // The next model keeps the effort where it has it.
            if(p.configId==='model') { state.model=p.value; if(!levels().includes(state.effort)) state.effort=levels()[0]; }
            if(p.configId==='budget'&&levels().includes(p.value)) state.effort=p.value;
            if(behavior==='usage' && p.configId==='model') update({sessionUpdate:'usage_update',used:7,size:200,cost:{amount:1250,currency:'credits'}});
            out({id,result:{configOptions:configOptions()}});
            if(behavior==='lags') { if(repeat) update(repeat); repeat={sessionUpdate:'config_option_update',configOptions:configOptions()}; }
          }
          if(method==='session/prompt') { const prompt={id,text:p.prompt.map(b=>b.text??`[${b.mimeType??b.name}]`).join('')};
            if(active===undefined) run(prompt); else if(waiting) { const take=waiting; waiting=undefined; take(prompt); } else queue.push(prompt); }
          if(method==='session/cancel'&&behavior!=='deaf') { [...ends].forEach(end=>end('stopped','failed')); cancel?.(); }
          if(asked.has(id)) { asked.get(id)(result); asked.delete(id); }
        });
        """;
}
