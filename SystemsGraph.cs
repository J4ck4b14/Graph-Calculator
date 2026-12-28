using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace GraphCalculator
{
    public enum SGKind { Event, Operation, Branch, Random, Source, Sink, Converter, Pool, PoolRef, StateRef, Variable, Parameter, Expression, Memory, Read, Write, Table, Wait, Call, Return, Stop, Chart }
    public enum SGWireKind { Execution, Data, Resource }
    public sealed class SGNode
    {
        public string Id {get;set;}=Guid.NewGuid().ToString("N");
        public SGKind Kind {get;set;}=SGKind.Operation;
        public string Name {get;set;}="Node";
        public double X {get;set;}=80; public double Y {get;set;}=80;
        public string Key {get;set;}=""; public string Formula {get;set;}="1";
        public string Value {get;set;}="0"; public string Target {get;set;}="";
        public string Assignments {get;set;}=""; public string Table {get;set;}="";
        public double Initial {get;set;}=0; public double Minimum {get;set;}=0; public double Maximum {get;set;}=100;
        public double Unit {get;set;}=0; public int Length {get;set;}=16;
        public string Notes {get;set;}="";
    }
    public sealed class SGWire
    {
        public string Id {get;set;}=Guid.NewGuid().ToString("N"); public SGWireKind Kind{get;set;}
        public string From{get;set;}="";public string To{get;set;}=""; public string Port{get;set;}="Next";
        // For random edges this is weight, for resource edges quantity, for data edges an input alias.
        public string Rule{get;set;}="1";
    }
    public sealed class SGGraph {public string Id{get;set;}=Guid.NewGuid().ToString("N");public string Name{get;set;}="Graph";public List<SGNode> Nodes{get;set;}=new();public List<SGWire> Wires{get;set;}=new();}
    public sealed class SGProject
    {
        public int Version{get;set;}=1;public string Name{get;set;}="New system";public string Root{get;set;}="root";public int Seed{get;set;}=1337;public int StepLimit{get;set;}=4000;
        public List<SGGraph> Graphs{get;set;}=new();
        public static readonly JsonSerializerOptions JsonOptions=new(){WriteIndented=true,PropertyNameCaseInsensitive=true,Converters={new System.Text.Json.Serialization.JsonStringEnumConverter()}};
        public SGProject Copy()=>JsonSerializer.Deserialize<SGProject>(JsonSerializer.Serialize(this,JsonOptions),JsonOptions)!;
        [System.Text.Json.Serialization.JsonIgnore] public SGGraph RootGraph=>Graphs.Single(g=>g.Id==Root);
        public static SGProject Empty(){var p=new SGProject();p.Graphs.Add(new(){Id="root",Name="Main"});p.RootGraph.Nodes.Add(new(){Kind=SGKind.Event,Name="Start",X=80,Y=80});return p;}
    }
    public static class SGPorts
    {
        public static bool State(SGKind k)=>k is SGKind.Variable or SGKind.Parameter or SGKind.Pool;
        public static bool DataOut(SGKind k)=>State(k)||k is SGKind.PoolRef or SGKind.StateRef or SGKind.Expression;
        public static bool DataIn(SGKind k)=>k is SGKind.Operation or SGKind.Branch or SGKind.Random or SGKind.Source or SGKind.Sink or SGKind.Converter or SGKind.Expression or SGKind.Read or SGKind.Write or SGKind.Table or SGKind.Wait or SGKind.Stop or SGKind.Chart;
        public static bool Executable(SGKind k)=>k is not (SGKind.Pool or SGKind.PoolRef or SGKind.StateRef or SGKind.Variable or SGKind.Parameter or SGKind.Expression or SGKind.Memory or SGKind.Chart);
        public static bool ExecIn(SGKind k)=>Executable(k)&&k!=SGKind.Event;
        public static string[] ExecOut(SGKind k)=>k switch{SGKind.Branch=>new[]{"True","False"},SGKind.Random=>new[]{"Pick"},SGKind.Source or SGKind.Sink or SGKind.Converter=>new[]{"Next","Blocked"},SGKind.Stop or SGKind.Return=>Array.Empty<string>(),_=>Executable(k)?new[]{"Next"}:Array.Empty<string>()};
        public static bool ResourceOut(SGKind k)=>k is SGKind.Source or SGKind.Converter or SGKind.Pool or SGKind.PoolRef;
        public static bool ResourceIn(SGKind k)=>k is SGKind.Pool or SGKind.PoolRef or SGKind.Converter or SGKind.Sink;
        public static bool CanConnect(SGKind a,SGKind b,SGWireKind kind,string port)=>kind switch{
            SGWireKind.Execution=>ExecOut(a).Contains(port)&&ExecIn(b),
            SGWireKind.Data=>DataOut(a)&&DataIn(b),
            SGWireKind.Resource=>ResourceOut(a)&&ResourceIn(b)&&((a is SGKind.Pool or SGKind.PoolRef) != (b is SGKind.Pool or SGKind.PoolRef)),_=>false};
    }
    public sealed record SGTrace(int Step,double Time,string Graph,string Node,string Detail,IReadOnlyDictionary<string,double> State);
    public sealed record SGResult(bool Success,bool Finished,int Steps,double Time,string Status,IReadOnlyDictionary<string,double> State,IReadOnlyDictionary<string,double> Metrics,IReadOnlyList<SGTrace> Trace,IReadOnlyDictionary<string,List<double>> Series);
    public sealed record SGStats(double Mean,double P10,double Median,double P90,double Min,double Max);
    public sealed record SGBatch(int Runs,int Success,int Finished,double MeanSteps,IReadOnlyDictionary<string,SGStats> Metrics,IReadOnlyDictionary<string,double[]> Distributions);

    // Compiles the editable document once. The engine is generic: no game-specific state names.
    public sealed class SGCompiled
    {
        public SGProject Project{get;} public Dictionary<string,SGGraph> Graphs{get;} public Dictionary<string,SGNode> States{get;} public Dictionary<string,SGNode> Memories{get;} public List<(SGGraph Graph, SGNode Node)> Charts{get;}
        internal Dictionary<string,CalculatorEngine.CompiledExpression> Expressions{get;}=new(StringComparer.Ordinal);
        internal Dictionary<string,(string Key, string Expr)[]> Writes{get;}=new();
        internal Dictionary<string,(string[] Header,double[][] Rows)> Tables{get;}=new();
        internal Dictionary<string,SGNode> Nodes{get;}=new();
        internal Dictionary<string,List<SGWire>> Out{get;}=new(); internal Dictionary<string,List<SGWire>> In{get;}=new();
        internal Dictionary<string,SGNode> Entry{get;}=new();
        static readonly Regex Identifier=new("^[A-Za-z_][A-Za-z0-9_]*$",RegexOptions.CultureInvariant);
        static readonly HashSet<string> Reserved=new(new[]{"rand","gauss","time","t","step","pi","e","true","false","run"},StringComparer.OrdinalIgnoreCase);
        static void Require(bool yes,string message){if(!yes)throw new ArgumentException(message);}
        static bool Finite(double x)=>double.IsFinite(x);
        public SGCompiled(SGProject input)
        {
            Project=input.Copy();Require(Project.Version==1&&Project.StepLimit is >=1 and <=50000&&Project.Graphs!=null&&Project.Graphs.Count is >=1 and <=100,"Invalid graph project or step limit (1–50,000).");
            Require(Project.Graphs.All(g=>g!=null&&!string.IsNullOrWhiteSpace(g.Id)&&!string.IsNullOrWhiteSpace(g.Name)&&g.Nodes!=null&&g.Wires!=null),"Invalid graph definition.");
            Graphs=Project.Graphs.ToDictionary(g=>g.Id,StringComparer.Ordinal);Require(Graphs.ContainsKey(Project.Root),"Root graph does not exist.");Require(Graphs.Values.Sum(g=>g.Nodes.Count)<=2000&&Graphs.Values.Sum(g=>g.Wires.Count)<=6000,"Graph size limit exceeded.");
            foreach(var g in Graphs.Values)
            {
                foreach(var n in g.Nodes){Require(n!=null&&!string.IsNullOrWhiteSpace(n.Id)&&!string.IsNullOrWhiteSpace(n.Name)&&Enum.IsDefined(n.Kind)&&Finite(n.X)&&Finite(n.Y),"Invalid node in "+g.Name);Require(Nodes.TryAdd(n.Id,n),"Duplicate node ID: "+n.Id);Out[n.Id]=new();In[n.Id]=new();}
                var entry=g.Nodes.Where(n=>n.Kind==SGKind.Event).ToArray();Require(entry.Length==1,$"{g.Name}: exactly one Event entry is required.");Entry[g.Id]=entry[0];
                var local=g.Nodes.ToDictionary(n=>n.Id,StringComparer.Ordinal);var ids=new HashSet<string>();
                foreach(var w in g.Wires){Require(w!=null&&ids.Add(w.Id)&&local.ContainsKey(w.From)&&local.ContainsKey(w.To)&&w.From!=w.To&&SGPorts.CanConnect(local[w.From].Kind,local[w.To].Kind,w.Kind,w.Port),$"{g.Name}: invalid or incompatible wire.");Out[w.From].Add(w);In[w.To].Add(w);}
            }
            var state=Nodes.Values.Where(n=>SGPorts.State(n.Kind)).ToArray();var memories=Nodes.Values.Where(n=>n.Kind==SGKind.Memory).ToArray();
            Require(state.Concat(memories).All(n=>Identifier.IsMatch(n.Key??"")&&!Reserved.Contains(n.Key)&&Finite(n.Initial)),"State keys must be valid unreserved expression identifiers.");
            Require(state.Concat(memories).Select(n=>n.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count()==state.Length+memories.Length,"State or memory keys must be unique across the project.");States=state.ToDictionary(n=>n.Key,StringComparer.OrdinalIgnoreCase);Memories=memories.ToDictionary(n=>n.Key,StringComparer.OrdinalIgnoreCase);
            foreach(var n in state){if(n.Kind==SGKind.Pool)Require(Finite(n.Maximum)&&n.Maximum>=0&&n.Initial>=0&&n.Initial<=n.Maximum&&Finite(n.Unit)&&n.Unit>=0&&OnGrid(n.Initial,n.Unit),"Invalid pool capacity, initial amount or minimum unit: "+n.Name);if(n.Kind==SGKind.Parameter)Require(Finite(n.Minimum)&&Finite(n.Maximum)&&n.Minimum<=n.Initial&&n.Initial<=n.Maximum,"Invalid parameter range: "+n.Name);}
            foreach(var n in memories)Require(n.Length is >=1 and <=10000,"Invalid indexed memory length: "+n.Name);
            Require(memories.Sum(n=>n.Length)<=100000,"Too much indexed memory.");
            Charts=Graphs.Values.SelectMany(g=>g.Nodes.Where(n=>n.Kind==SGKind.Chart).Select(n=>(g,n))).ToList();Require(Charts.Select(x=>x.Node.Name).Distinct().Count()==Charts.Count,"Chart names must be unique.");
            foreach(var (g,n) in Graphs.Values.SelectMany(g=>g.Nodes.Select(n=>(g,n))))
            {
                var exec=Out[n.Id].Where(w=>w.Kind==SGWireKind.Execution).ToArray();Require(n.Kind==SGKind.Random||exec.GroupBy(w=>w.Port).All(a=>a.Count()==1),$"{g.Name}/{n.Name}: execution output must have one destination (use Random for a weighted choice).");
                if(SGPorts.Executable(n.Kind)&&n.Kind is not (SGKind.Stop or SGKind.Return))foreach(var port in SGPorts.ExecOut(n.Kind).Where(x=>x!="Blocked"))Require(exec.Any(w=>w.Port==port),$"{g.Name}/{n.Name}: connect {port}.");
                if(n.Kind==SGKind.Call)Require(Graphs.ContainsKey(n.Target)&&n.Target!=Project.Root,$"{n.Name}: choose a subgraph.");
                if(n.Kind==SGKind.Return)Require(g.Id!=Project.Root,"Return belongs inside a subgraph, not the root.");
                if(n.Kind==SGKind.Stop)Require(g.Id==Project.Root,"Stop belongs in the root. Use Return in a subgraph.");
                var incoming=In[n.Id].Where(w=>w.Kind==SGWireKind.Data).ToArray();Require(incoming.All(w=>Identifier.IsMatch(w.Rule??"")&&!Reserved.Contains(w.Rule)&&!States.ContainsKey(w.Rule))&&incoming.Select(w=>w.Rule).Distinct(StringComparer.OrdinalIgnoreCase).Count()==incoming.Length,$"{n.Name}: data aliases must be unique, valid and not shadow state.");
                if(n.Kind is SGKind.PoolRef or SGKind.StateRef)Require(States.TryGetValue(n.Key??"",out var reference)&&(n.Kind!=SGKind.PoolRef||reference.Kind==SGKind.Pool),$"{n.Name}: unknown or incompatible referenced state.");
                foreach(var w in Out[n.Id].Where(w=>(w.Kind==SGWireKind.Resource&&(n.Kind is SGKind.Source or SGKind.Converter))||n.Kind==SGKind.Random&&w.Kind==SGWireKind.Execution))Compile(w.Rule,n);
                if(n.Kind is SGKind.Sink or SGKind.Converter)foreach(var w in In[n.Id].Where(w=>w.Kind==SGWireKind.Resource))Compile(w.Rule,n);
                if(n.Kind is SGKind.Branch or SGKind.Expression or SGKind.Read or SGKind.Write or SGKind.Table or SGKind.Wait or SGKind.Stop or SGKind.Chart)Compile(n.Formula,n);
                if(n.Kind==SGKind.Operation){var a=(n.Assignments??"").Split(new[]{';','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(line=>{int eq=line.IndexOf('=');Require(eq>0,$"{n.Name}: use key = expression; syntax.");string key=line[..eq].Trim(),expr=line[(eq+1)..].Trim();Writable(key,n);Compile(expr,n);return(key,expr);}).ToArray();Require(a.Select(w=>w.key).Distinct(StringComparer.OrdinalIgnoreCase).Count()==a.Length,$"{n.Name}: duplicate assignment.");Writes[n.Id]=a;}
                if(n.Kind is SGKind.Read or SGKind.Write){Require(Memories.ContainsKey(n.Key),$"{n.Name}: unknown memory {n.Key}.");if(n.Kind==SGKind.Read)Writable(n.Target,n);else Compile(n.Value,n);}
                if(n.Kind==SGKind.Table){var lines=(n.Table??"").Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);Require(lines.Length>=2,$"{n.Name}: table needs header and rows.");var header=lines[0].Split(',').Select(s=>s.Trim()).ToArray();Require(header.Length<=128&&header.Distinct(StringComparer.OrdinalIgnoreCase).Count()==header.Length,$"{n.Name}: duplicate table columns.");foreach(var key in header)Writable(key,n);var rows=lines.Skip(1).Select(line=>line.Split(',').Select(x=>double.Parse(x.Trim(),CultureInfo.InvariantCulture)).ToArray()).ToArray();Require(rows.Length<=10000&&rows.All(r=>r.Length==header.Length&&r.All(Finite)),$"{n.Name}: invalid numeric table rows.");Tables[n.Id]=(header,rows);}
            }
            // Validate formula variable names in the context of their consumer (including edge formulas).
            foreach(var n in Nodes.Values){var aliases=In[n.Id].Where(w=>w.Kind==SGWireKind.Data).Select(w=>w.Rule).ToHashSet(StringComparer.OrdinalIgnoreCase);foreach(var expr in Formulae(n)){foreach(var v in Expressions[expr].Variables)Require(States.ContainsKey(v)||aliases.Contains(v)||Reserved.Contains(v),$"{n.Name}: unknown variable '{v}'.");}}
            var visit=new HashSet<string>();var done=new HashSet<string>();void Dfs(string id){if(done.Contains(id))return;Require(visit.Add(id),"Data connection cycle detected.");foreach(var w in In[id].Where(w=>w.Kind==SGWireKind.Data))Dfs(w.From);visit.Remove(id);done.Add(id);}foreach(var id in Nodes.Keys)Dfs(id);
        }
        IEnumerable<string> Formulae(SGNode n){if(n.Kind is SGKind.Branch or SGKind.Expression or SGKind.Read or SGKind.Write or SGKind.Table or SGKind.Wait or SGKind.Stop or SGKind.Chart)yield return n.Formula;if(n.Kind==SGKind.Write)yield return n.Value;if(Writes.TryGetValue(n.Id,out var a))foreach(var x in a)yield return x.Expr;foreach(var w in Out[n.Id].Where(w=>(w.Kind==SGWireKind.Resource&&(n.Kind is SGKind.Source or SGKind.Converter))||n.Kind==SGKind.Random&&w.Kind==SGWireKind.Execution))yield return w.Rule;if(n.Kind is SGKind.Sink or SGKind.Converter)foreach(var w in In[n.Id].Where(w=>w.Kind==SGWireKind.Resource))yield return w.Rule;}
        void Writable(string key,SGNode n){Require(States.TryGetValue(key??"",out var s)&&s.Kind!=SGKind.Parameter,$"{n.Name}: target '{key}' must be an existing mutable state or pool.");}
        void Compile(string expr,SGNode n){Require(!string.IsNullOrWhiteSpace(expr),$"{n.Name}: formula is empty.");if(!Expressions.ContainsKey(expr))try{Expressions[expr]=CalculatorEngine.Compile(expr);}catch(Exception ex){throw new ArgumentException($"{n.Name}: invalid formula {expr}: {ex.Message}");}}
        internal static bool OnGrid(double amount,double unit)=>unit<=0||Math.Abs(amount/unit-Math.Round(amount/unit))<=1e-8*Math.Max(1,Math.Abs(amount/unit));
    }
    public sealed class SGSession
    {
        readonly SGCompiled model;readonly EconomyDeterministicRandom rng;readonly bool capture; readonly Dictionary<string,double> state=new(StringComparer.OrdinalIgnoreCase);readonly Dictionary<string,double[]> memory=new(StringComparer.OrdinalIgnoreCase);readonly Stack<(string Graph,string? Next)> calls=new();readonly List<SGTrace> trace=new();readonly Dictionary<string,List<double>> series=new();
        string graph;string? current;int steps;double time;bool finished,success,terminal;string status="Ready";double sample,normal;
        public bool Done=>terminal;public string? CurrentNode=>current;public string ActiveGraph=>graph;public IReadOnlyDictionary<string,double> State=>state;
        public SGSession(SGCompiled compiled,long seed,bool captureTrace=true,IReadOnlyDictionary<string,double>? parameters=null)
        {model=compiled;rng=new(seed);capture=captureTrace;foreach(var (key,n) in model.States){double value=parameters!=null&&n.Kind==SGKind.Parameter&&parameters.TryGetValue(key,out double v)?v:n.Initial;if(!double.IsFinite(value)||n.Kind==SGKind.Parameter&&(value<n.Minimum||value>n.Maximum))throw new ArgumentException("Invalid parameter "+key);state[key]=value;}foreach(var (key,n) in model.Memories)memory[key]=Enumerable.Repeat(n.Initial,n.Length).ToArray();foreach(var c in model.Charts)series[c.Node.Name]=new();graph=model.Project.Root;current=model.Entry[graph].Id;SampleCharts();}
        double Eval(SGNode n,string expr){var vars=new Dictionary<string,double>(state,StringComparer.OrdinalIgnoreCase){["rand"]=sample,["gauss"]=normal,["t"]=time,["time"]=time,["step"]=steps,["run"]=0};foreach(var w in model.In[n.Id].Where(w=>w.Kind==SGWireKind.Data)){var src=model.Nodes[w.From];vars[w.Rule]=(SGPorts.State(src.Kind)||src.Kind is SGKind.PoolRef or SGKind.StateRef)?state[src.Key]:Eval(src,src.Formula);}double value=model.Expressions[expr].Evaluate(vars);if(!double.IsFinite(value))throw new InvalidOperationException("Non-finite formula: "+expr);return value;}
        string? Next(SGNode n,string port="Next")=>model.Out[n.Id].FirstOrDefault(w=>w.Kind==SGWireKind.Execution&&w.Port==port)?.To;
        void Record(SGNode n,string detail){status=detail;if(capture)trace.Add(new(steps,time,model.Graphs[graph].Name,n.Name,detail,new Dictionary<string,double>(state,StringComparer.OrdinalIgnoreCase)));}
        void SampleCharts(){if(!capture)return;foreach(var (_,n) in model.Charts){try{series[n.Name].Add(Eval(n,n.Formula));}catch{series[n.Name].Add(double.NaN);}}}
        bool Apply(Dictionary<string,double> values,bool blocked=false)
        {
            foreach(var (key,value) in values){if(!double.IsFinite(value))throw new InvalidOperationException("Non-finite state "+key);var n=model.States[key];if(n.Kind==SGKind.Pool&&(value< -1e-8||value>n.Maximum+1e-8||!SGCompiled.OnGrid(value,n.Unit))){if(blocked)return false;throw new InvalidOperationException("Pool constraint violated: "+key+" = "+value.ToString("G",CultureInfo.InvariantCulture));}}
            foreach(var (key,value) in values){var n=model.States[key];state[key]=n.Kind==SGKind.Pool?Math.Clamp(n.Unit>0?Math.Round(value/n.Unit)*n.Unit:value,0,n.Maximum):value;}return true;
        }
        bool Transfer(SGNode n)
        {
            var delta=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
            foreach(var w in model.In[n.Id].Where(w=>w.Kind==SGWireKind.Resource)){var pool=model.States[model.Nodes[w.From].Key];double q=Eval(n,w.Rule);if(q<0)throw new InvalidOperationException("Negative resource quantity");if(!SGCompiled.OnGrid(q,pool.Unit))return false;delta[pool.Key]=delta.GetValueOrDefault(pool.Key)-q;if(-delta[pool.Key]>state[pool.Key]+1e-8)return false;}
            foreach(var w in model.Out[n.Id].Where(w=>w.Kind==SGWireKind.Resource)){var pool=model.States[model.Nodes[w.To].Key];double q=Eval(n,w.Rule);if(q<0)throw new InvalidOperationException("Negative resource quantity");if(!SGCompiled.OnGrid(q,pool.Unit))return false;delta[pool.Key]=delta.GetValueOrDefault(pool.Key)+q;}
            return Apply(delta.ToDictionary(x=>x.Key,x=>state[x.Key]+x.Value,StringComparer.OrdinalIgnoreCase),true);
        }
        static int Index(double v,int length){if(v<0||v>=length||v!=Math.Floor(v))throw new InvalidOperationException("Index outside table or memory.");return (int)v;}
        public void Step()
        {
            if(terminal)return;if(current==null){terminal=true;status="Execution ended without Stop or Return.";return;}if(steps>=model.Project.StepLimit){terminal=true;status="Step limit reached.";return;}
            var n=model.Nodes[current];steps++;sample=rng.NextDouble();normal=rng.NextNormal();string? next=Next(n);string detail="Executed";
            try
            {
                switch(n.Kind)
                {
                    case SGKind.Event: detail="Entered";break;
                    case SGKind.Operation: var a=model.Writes[n.Id].ToDictionary(x=>x.Key,x=>Eval(n,x.Expr),StringComparer.OrdinalIgnoreCase);Apply(a);detail=string.Join(" · ",a.Select(x=>x.Key+"="+x.Value.ToString("0.###",CultureInfo.InvariantCulture)));break;
                    case SGKind.Branch: bool test=Eval(n,n.Formula)>0;next=Next(n,test?"True":"False");detail=test?"True":"False";break;
                    case SGKind.Random: var edges=model.Out[n.Id].Where(w=>w.Kind==SGWireKind.Execution).Select(w=>(Wire:w,Weight:Eval(n,w.Rule))).ToArray();if(edges.Any(w=>w.Weight<0))throw new InvalidOperationException("Negative random weight.");double total=edges.Sum(w=>w.Weight);if(total<=0||!double.IsFinite(total))throw new InvalidOperationException("Random node has no positive finite weight.");double roll=rng.NextDouble()*total;var chosen=edges.Last(w=>w.Weight>0).Wire;foreach(var e in edges){roll-=e.Weight;if(roll<0){chosen=e.Wire;break;}}next=chosen.To;detail="Selected "+model.Nodes[next].Name;break;
                    case SGKind.Source:case SGKind.Sink:case SGKind.Converter: bool ok=Transfer(n);next=Next(n,ok?"Next":"Blocked");if(!ok&&next==null)throw new InvalidOperationException("Resource transaction blocked; connect Blocked to handle it.");detail=ok?"Atomic resource transfer":"Blocked; no balances changed";break;
                    case SGKind.Read: var r=memory[n.Key];int ri=Index(Eval(n,n.Formula),r.Length);Apply(new(StringComparer.OrdinalIgnoreCase){[n.Target]=r[ri]});detail=$"{n.Key}[{ri}] → {n.Target}";break;
                    case SGKind.Write: var m=memory[n.Key];int i=Index(Eval(n,n.Formula),m.Length);m[i]=Eval(n,n.Value);detail=$"{n.Key}[{i}] = {m[i]:0.###}";break;
                    case SGKind.Table: var table=model.Tables[n.Id];int row=Index(Eval(n,n.Formula),table.Rows.Length);Apply(table.Header.Select((key,j)=>(key,table.Rows[row][j])).ToDictionary(x=>x.key,x=>x.Item2,StringComparer.OrdinalIgnoreCase));detail="Read row "+row;break;
                    case SGKind.Wait: double interval=Eval(n,n.Formula);if(interval<0||!double.IsFinite(time+interval))throw new InvalidOperationException("Invalid wait.");time+=interval;detail="Time advanced by "+interval.ToString("0.###",CultureInfo.InvariantCulture);break;
                    case SGKind.Call: if(calls.Count>=64)throw new InvalidOperationException("Subgraph call depth exceeds 64.");Record(n,"Call "+model.Graphs[n.Target].Name);calls.Push((graph,next));graph=n.Target;current=model.Entry[graph].Id;SampleCharts();return;
                    case SGKind.Return: if(calls.Count==0)throw new InvalidOperationException("Return without caller.");Record(n,"Returned");var frame=calls.Pop();graph=frame.Graph;current=frame.Next;SampleCharts();return;
                    case SGKind.Stop: success=Eval(n,n.Formula)>0;finished=terminal=true;detail=success?"Completed (success)":"Completed (failure)";next=null;break;
                    default:throw new InvalidOperationException("Non-executable node reached.");
                }
                Record(n,detail);current=next;SampleCharts();if(!terminal&&next==null){terminal=true;status="Execution ended without Stop or Return.";}
            }
            catch(Exception ex){terminal=true;finished=false;success=false;Record(n,"Error: "+ex.Message);}
        }
        public SGResult Result(){var metrics=new Dictionary<string,double>();foreach(var (_,n) in model.Charts){try{metrics[n.Name]=Eval(n,n.Formula);}catch{metrics[n.Name]=double.NaN;}}return new(success,finished,steps,time,status,new Dictionary<string,double>(state,StringComparer.OrdinalIgnoreCase),metrics,trace.ToArray(),series.ToDictionary(x=>x.Key,x=>x.Value.ToList()));}
    }
    public static class SGSimulation
    {
        public static SGResult Run(SGCompiled model,long seed,bool trace=false,CancellationToken cancel=default,IReadOnlyDictionary<string,double>? parameters=null){var s=new SGSession(model,seed,trace,parameters);while(!s.Done){cancel.ThrowIfCancellationRequested();s.Step();}return s.Result();}
        public static SGBatch Batch(SGCompiled model,int runs,CancellationToken cancel=default,IReadOnlyDictionary<string,double>? parameters=null)
        {if(runs is <1 or >10000)throw new ArgumentOutOfRangeException(nameof(runs));var values=model.Charts.ToDictionary(c=>c.Node.Name,c=>new List<double>());int success=0,finished=0;double steps=0;for(int i=0;i<runs;i++){cancel.ThrowIfCancellationRequested();var r=Run(model,unchecked((long)model.Project.Seed+i*1000003L),false,cancel,parameters);if(r.Status.StartsWith("Error:",StringComparison.Ordinal)||r.Status.StartsWith("Execution ended",StringComparison.Ordinal))throw new InvalidOperationException($"Agent {i+1}: {r.Status}");if(r.Success)success++;if(r.Finished)finished++;steps+=r.Steps;foreach(var metric in r.Metrics){if(!double.IsFinite(metric.Value))throw new InvalidOperationException("Invalid chart formula: "+metric.Key);values[metric.Key].Add(metric.Value);}}var dist=values.ToDictionary(k=>k.Key,k=>k.Value.OrderBy(x=>x).ToArray());return new(runs,success,finished,steps/runs,dist.ToDictionary(k=>k.Key,k=>{var a=k.Value;double P(double p)=>a[(int)Math.Clamp(Math.Ceiling(p*a.Length)-1,0,a.Length-1)];return new SGStats(a.Average(),P(.1),P(.5),P(.9),a[0],a[^1]);}),dist);}
    }

    // A data-only example: every rule, formula, table, edge and node can be edited in the workspace.
    public static class SGExamples
    {
        sealed class Builder
        {
            public SGGraph Graph;public Builder(SGGraph g){Graph=g;}
            public SGNode N(SGKind kind,string name,double x,double y,string formula="1",string assignments="",string key="",string target="",string value="0")
            {var n=new SGNode{Kind=kind,Name=name,X=x,Y=y,Formula=formula,Assignments=assignments,Key=key,Target=target,Value=value};Graph.Nodes.Add(n);return n;}
            public void E(SGNode from,SGNode to,string port="Next",string rule="1",SGWireKind kind=SGWireKind.Execution)=>Graph.Wires.Add(new(){From=from.Id,To=to.Id,Port=port,Rule=rule,Kind=kind});
            public void Chain(params SGNode[] nodes){for(int i=1;i<nodes.Length;i++)E(nodes[i-1],nodes[i]);}
            public SGNode Op(string name,double x,double y,string writes)=>N(SGKind.Operation,name,x,y,assignments:writes);
            public SGNode Ref(string key,double x,double y)=>N(SGKind.PoolRef,key,x,y,key:key);
        }
        public static SGProject Loot()
        {
            var p=SGProject.Empty();p.Name="Weighted rewards";var b=new Builder(p.RootGraph);var start=p.RootGraph.Nodes[0];start.Name="Enemy defeated";
            var gold=b.N(SGKind.Pool,"Gold",550,40,key:"gold");gold.Maximum=1e9;gold.Unit=1;var drop=b.N(SGKind.Source,"Gold reward",285,80);var random=b.N(SGKind.Random,"Drop chance",500,190);var choose=b.N(SGKind.Random,"Weighted item",745,115);var end=b.N(SGKind.Stop,"Done",1300,245);
            var qty=b.N(SGKind.Expression,"Roll 0–10",60,235,formula:"floor(rand*11)");b.E(qty,drop,"Value","rolled",SGWireKind.Data);b.Chain(start,drop,random);b.E(drop,gold,"Resource","rolled",SGWireKind.Resource);b.E(random,choose,"Pick","0.05");b.E(random,end,"Pick","0.95");
            int j=0;foreach(var (name,weight) in new[]{("Common",60),("Uncommon",20),("Rare",15),("Legendary",5)}){var pool=b.N(SGKind.Pool,name,1170,20+j*125,key:"loot"+j);pool.Maximum=1e9;pool.Unit=1;var source=b.N(SGKind.Source,name+" reward",940,20+j*125);b.E(choose,source,"Pick",weight.ToString(CultureInfo.InvariantCulture));b.E(source,pool,"Resource","1",SGWireKind.Resource);b.E(source,end);b.N(SGKind.Chart,name+" count",1450,20+j*125,formula:pool.Key);j++;}b.N(SGKind.Chart,"Gold per defeat",1450,540,formula:"gold");return p;
        }
        public static SGProject AshenPass()
        {
            var p=new SGProject{Name="Ashen Pass",StepLimit=8000};SGGraph G(string id,string name){var g=new SGGraph{Id=id,Name=name};p.Graphs.Add(g);return g;}
            var root=G("root","Journey");var hub=G("hub","Hub & equipment");var encounter=G("encounter","Resolve encounter");var battle=G("combat","Combat phase & learning");var rewards=G("rewards","Reward table");var death=G("death","Death & deposit");var recovery=G("recovery","Recover deposit");var data=G("state","Shared state & dashboard");
            var b=new Builder(root);var entry=b.N(SGKind.Event,"Start run",60,90);var rest=b.N(SGKind.Call,"Visit hub",290,90,target:"hub");var fight=b.N(SGKind.Call,"Encounter",520,90,target:"encounter");var died=b.N(SGKind.Branch,"Player died?",750,90,formula:"dead>0");var drop=b.N(SGKind.Call,"On death",990,20,target:"death");var limit=b.N(SGKind.Branch,"Retry budget?",1220,20,formula:"deaths<deathlimit");var fail=b.N(SGKind.Stop,"Run failed",1450,20,formula:"0");var complete=b.N(SGKind.Branch,"Route completed?",990,240,formula:"pos>=routecount");var win=b.N(SGKind.Stop,"Route cleared",1230,240,formula:"1");
            var begin=b.Op("Record initial wallet",60,260,"startinggold=gold");b.Chain(entry,begin,rest,fight,died);b.E(died,drop,"True");b.E(drop,limit);b.E(limit,rest,"True");b.E(limit,fail,"False");b.E(died,complete,"False");b.E(complete,win,"True");b.E(complete,fight,"False");
            b=new Builder(data);var de=b.N(SGKind.Event,"Shared definitions",50,50);var dr=b.N(SGKind.Return,"Return",280,50);b.E(de,dr);
            var poolKeys=new[]{("gold",25d),("grave",0d),("xp",0d),("common",0d),("uncommon",0d),("rare",0d),("legendary",0d)};
            for(int i=0;i<poolKeys.Length;i++){var (key,v)=poolKeys[i];var n=b.N(SGKind.Pool,key,50+220*(i%4),200+125*(i/4),key:key);n.Initial=v;n.Maximum=1e12;n.Unit=1;}
            var vars=new (string,double)[]{("startinggold",25),("pos",0),("farthest",0),("phase",0),("dead",0),("deaths",0),("trips",0),("gravepos",-1),("earned",0),("lost",0),("spent",0),("recovered",0),("health",100),("potions",3),("weapontier",0),("weaponpower",20),("weapontype",0),("armortier",0),("armorprotection",.08),("armortype",-1),("armormatch",0),("baserisk",0),("floorrisk",0),("healthloss",0),("phasecount",1),("phasescale",1),("rewardmin",0),("rewardmax",0),("rewardxp",0),("family",0),("archetype",0),("persistent",0),("slash",1),("blunt",1),("pierce",1),("fire",1),("attacktype",0),("cleared",0),("locallearn",0),("familylearn",0),("archetypelearn",0),("globallearn",0),("effective",1),("protection",0),("odds",0),("risk",0),("reward",0)};
            for(int i=0;i<vars.Length;i++){var(key,v)=vars[i];var n=b.N(SGKind.Variable,key,50+220*(i%6),510+105*(i/6),key:key);n.Initial=v;}
            int mi=0;foreach(var (key,len) in new[]{("localmemory",24),("familymemory",3),("archetypememory",4),("worldmemory",8)}){var n=b.N(SGKind.Memory,key,50+220*mi++,1430,key:key);n.Length=len;}
            var parameters=new[]{("difficulty",1d,.25,3d),("skill",1d,.25,3d),("learning",.2,0d,.8),("goldscale",1d,0d,3d),("pricescale",1d,.25,3d),("dropchance",.05,0d,1d),("deathlimit",30d,1d,80d),("routecount",8d,8d,8d)};int pi=0;
            foreach(var (key,v,min,max) in parameters){var n=b.N(SGKind.Parameter,key,50+220*(pi%4),1660+125*(pi/4),key:key);pi++;n.Initial=v;n.Minimum=min;n.Maximum=max;}
            var metrics=new[]{("Maximum progress","farthest"),("Deaths","deaths"),("Gold generated","earned"),("Gold lost permanently","lost"),("Gold recovered","recovered"),("Gold spent","spent"),("Gold wallet","gold"),("Gold deposit","grave"),("Loot retained","common+uncommon+rare+legendary"),("Current phase risk","risk"),("Accounting error","startinggold+earned-gold-grave-spent-lost")};int ci=0;foreach(var (name,expr) in metrics){b.N(SGKind.Chart,name,50+240*(ci%5),1980+125*(ci/5),formula:expr);ci++;}
            // Hub uses only ordinary conditional branches and atomic assignments.
            b=new Builder(hub);var h=b.N(SGKind.Event,"Enter hub",50,80);var reset=b.Op("Restore renewable supplies",280,80,"health=100;potions=3;pos=0;phase=0;dead=0;trips=trips+1");var armor3=b.N(SGKind.Branch,"Can buy plate?",520,80,formula:"and(armortier<2,gold>=round(220*pricescale))");var buy3=b.Op("Buy riveted plate",765,20,"gold=gold-round(220*pricescale);spent=spent+round(220*pricescale);armortier=2;armorprotection=.43;armortype=1;armormatch=.12");var armor2=b.N(SGKind.Branch,"Can buy leather?",765,210,formula:"and(armortier<1,gold>=round(75*pricescale))");var buy2=b.Op("Buy leather",1010,145,"gold=gold-round(75*pricescale);spent=spent+round(75*pricescale);armortier=1;armorprotection=.22;armortype=0;armormatch=.12");var w3=b.N(SGKind.Branch,"Can buy ember blade?",1260,80,formula:"and(weapontier<3,gold>=round(325*pricescale))");var wb3=b.Op("Buy ember blade",1500,20,"gold=gold-round(325*pricescale);spent=spent+round(325*pricescale);weapontier=3;weaponpower=48;weapontype=3");var w2=b.N(SGKind.Branch,"Can buy spear?",1500,210,formula:"and(weapontier<2,gold>=round(180*pricescale))");var wb2=b.Op("Buy spear",1740,140,"gold=gold-round(180*pricescale);spent=spent+round(180*pricescale);weapontier=2;weaponpower=38;weapontype=2");var w1=b.N(SGKind.Branch,"Can buy mace?",1740,320,formula:"and(weapontier<1,gold>=round(95*pricescale))");var wb1=b.Op("Buy mace",1980,250,"gold=gold-round(95*pricescale);spent=spent+round(95*pricescale);weapontier=1;weaponpower=31;weapontype=1");var ret=b.N(SGKind.Return,"Depart",2220,90);
            b.Chain(h,reset,armor3);b.E(armor3,buy3,"True");b.E(armor3,armor2,"False");b.E(buy3,w3);b.E(armor2,buy2,"True");b.E(armor2,w3,"False");b.E(buy2,w3);b.E(w3,wb3,"True");b.E(w3,w2,"False");b.E(wb3,ret);b.E(w2,wb2,"True");b.E(w2,w1,"False");b.E(wb2,ret);b.E(w1,wb1,"True");b.E(w1,ret,"False");b.E(wb1,ret);
            // Ordered route rows are numeric definitions, not logic embedded in the engine.
            b=new Builder(encounter);var e=b.N(SGKind.Event,"Arrive",40,90);var table=b.N(SGKind.Table,"Encounter definitions",285,90,formula:"pos");table.Notes="Rows: 0 broken bridge (guard), 1 cliff (archer), 2 woods (hound), 3 gatehouse (guard), 4 courtyard (miniboss), 5 stairs (archer), 6 hall (hound), 7 sanctum (three-phase boss).";
            table.Table="baserisk,floorrisk,healthloss,phasecount,phasescale,rewardmin,rewardmax,rewardxp,family,archetype,persistent,slash,blunt,pierce,fire,attacktype\n.09,.013,.12,1,1,12,37,8,0,0,0,1.15,1,1,1,0\n.13,.02,.14,1,1,17,52,10,0,1,0,1,1,1.2,1,2\n.18,.025,.18,1,1,22,67,13,1,2,0,1,1,1,1.6,0\n.09,.013,.12,1,1,12,37,8,0,0,0,1.15,1,1,1,0\n.26,.04,.21,1,1,75,225,50,0,3,1,.55,1.5,1.2,1,1\n.13,.02,.14,1,1,17,52,10,0,1,0,1,1,1.2,1,2\n.18,.025,.18,1,1,22,67,13,1,2,0,1,1,1,1.6,0\n.35,.06,.23,3,1.28,200,600,100,2,3,1,.45,1.65,1,.7,1";
            var check=b.N(SGKind.Branch,"Deposit here?",530,90,formula:"and(gravepos==pos,grave>0)");var rec=b.N(SGKind.Call,"Recover",775,20,target:"recovery");var read=b.N(SGKind.Read,"Read world state",775,220,formula:"pos",key:"worldmemory",target:"cleared");var skip=b.N(SGKind.Branch,"Already defeated?",1015,220,formula:"and(persistent>0,cleared>0)");var cb=b.N(SGKind.Call,"Resolve combat",1255,110,target:"combat");var dead=b.N(SGKind.Branch,"Dead?",1495,110,formula:"dead>0");var rr=b.N(SGKind.Return,"Return",1980,110);var loot=b.N(SGKind.Call,"Drop rewards",1735,240,target:"rewards");var mark=b.N(SGKind.Write,"Mark defeated",1980,345,formula:"pos",key:"worldmemory",value:"1");var advance=b.Op("Advance route",2220,345,"farthest=max(farthest,pos+1);pos=pos+1;phase=0");
            b.Chain(e,table,check);b.E(check,rec,"True");b.E(check,read,"False");b.E(rec,read);b.E(read,skip);b.E(skip,advance,"True");b.E(skip,cb,"False");b.E(cb,dead);b.E(dead,rr,"True");b.E(dead,loot,"False");b.Chain(loot,mark,advance,rr);
            b=new Builder(battle);var ce=b.N(SGKind.Event,"Phase begins",40,90);var rl=b.N(SGKind.Read,"Encounter familiarity",280,90,key:"localmemory",target:"locallearn",formula:"pos*3+phase");var rf=b.N(SGKind.Read,"Family familiarity",520,90,key:"familymemory",target:"familylearn",formula:"family");var ra=b.N(SGKind.Read,"Archetype familiarity",760,90,key:"archetypememory",target:"archetypelearn",formula:"archetype");var effects=b.Op("Damage & affinity",1000,90,"effective=weaponpower/20*if(weapontype==0,slash,if(weapontype==1,blunt,if(weapontype==2,pierce,fire)));protection=min(.95,armorprotection+if(armortype==attacktype,armormatch,0))");var odds=b.Op("Adjusted odds",1240,90,"odds=min(.99,baserisk*phasescale^phase)/(1-min(.99,baserisk*phasescale^phase))*difficulty/skill/max(.05,effective)*(1-protection)/max(.1,health/100)");var risk=b.Op("Learning-adjusted risk",1480,90,"risk=min(floorrisk,odds/(1+odds))+(odds/(1+odds)-min(floorrisk,odds/(1+odds)))*exp(-learning*(locallearn+.2*ln(1+familylearn)+.35*ln(1+archetypelearn)+.15*ln(1+globallearn)))");var wl=b.N(SGKind.Write,"Learn encounter",1480,260,formula:"pos*3+phase",key:"localmemory",value:"locallearn+1");var wf=b.N(SGKind.Write,"Learn family",1240,260,formula:"family",key:"familymemory",value:"familylearn+1");var wa=b.N(SGKind.Write,"Learn archetype",1000,260,formula:"archetype",key:"archetypememory",value:"archetypelearn+1");var glearn=b.Op("General experience",760,260,"globallearn=globallearn+1");var roll=b.N(SGKind.Random,"Combat outcome",520,260);var loss=b.Op("Defeated",280,260,"dead=1;health=0");var end=b.N(SGKind.Return,"Combat finished",40,420);var survival=b.Op("Win phase",520,445,"health=max(1,health-round(100*healthloss*(1-protection)/max(.5,sqrt(effective))));phase=phase+1");var heal=b.N(SGKind.Branch,"Use potion?",760,445,formula:"and(potions>0,health<55)");var use=b.Op("Consume potion",1000,445,"potions=potions-1;health=min(100,health+35)");var all=b.N(SGKind.Branch,"All phases cleared?",1240,445,formula:"phase>=phasecount");var wait=b.N(SGKind.Wait,"Combat time",1480,445,formula:"1");b.Chain(ce,rl,rf,ra,effects,odds,risk,wl,wf,wa,glearn,roll);b.E(roll,loss,"Pick","risk");b.E(roll,survival,"Pick","1-risk");b.E(loss,end);b.Chain(survival,heal);b.E(heal,use,"True");b.E(heal,all,"False");b.E(use,all);b.E(all,end,"True");b.E(all,wait,"False");b.E(wait,rl);
            b=new Builder(rewards);var re=b.N(SGKind.Event,"Victory",40,95);var amount=b.Op("Roll quantity",280,95,"reward=round(floor(rewardmin+rand*(rewardmax-rewardmin+1))*goldscale)");var source=b.N(SGKind.Source,"Gold + experience",520,95);var money=b.Ref("gold",520,20);money.Y=-50;var xp=b.Ref("xp",760,-50);var tally=b.Op("Track income",760,95,"earned=earned+reward");var chance=b.N(SGKind.Random,"Item drops?",1000,95);var pick=b.N(SGKind.Random,"Rarity table",1240,30);var rend=b.N(SGKind.Return,"Loot complete",1960,220);b.Chain(re,amount,source,tally,chance);b.E(source,money,"Resource","reward",SGWireKind.Resource);b.E(source,xp,"Resource","rewardxp",SGWireKind.Resource);b.E(chance,pick,"Pick","dropchance");b.E(chance,rend,"Pick","1-dropchance");int li=0;foreach(var (key,weight) in new[]{("common",60),("uncommon",20),("rare",15),("legendary",5)}){var item=b.N(SGKind.Source,key+" loot",1480,20+li*140);var pool=b.Ref(key,1720,20+li*140);b.E(pick,item,"Pick",weight.ToString(CultureInfo.InvariantCulture));b.E(item,pool,"Resource","1",SGWireKind.Resource);b.E(item,rend);li++;}
            b=new Builder(death);var d=b.N(SGKind.Event,"Death",50,85);var atom=b.Op("Replace deposit atomically",300,85,"lost=lost+grave;grave=gold;gold=0;gravepos=pos;deaths=deaths+1;dead=1");atom.Notes="All assignments read the same pre-event state, then commit together. Old deposit is permanently lost.";var rr2=b.N(SGKind.Return,"Respawn at hub",550,85);b.Chain(d,atom,rr2);
            b=new Builder(recovery);var r0=b.N(SGKind.Event,"Recovery point reached",50,85);var r1=b.Op("Recover deposit atomically",300,85,"gold=gold+grave;recovered=recovered+grave;grave=0;gravepos=-1");var r2=b.N(SGKind.Return,"Continue exploring",550,85);b.Chain(r0,r1,r2);
            return p;
        }
    }
}
