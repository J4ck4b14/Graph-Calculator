using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GraphCalculator
{
    // Portable scenario data. The simulator does not depend on WPF or on the economy clock.
    public sealed class SystemScenario
    {
        public int Version { get; set; } = 1;
        public string Name { get; set; } = "Ashen pass";
        public int InitialGold { get; set; } = 25;
        public int MaxHealth { get; set; } = 100;
        public int Potions { get; set; } = 3;
        public int HealAmount { get; set; } = 35;
        public double HealBelow { get; set; } = .55;
        public string InitialWeapon { get; set; } = "blade";
        public string InitialArmor { get; set; } = "cloth";
        public List<SystemEnemy> Enemies { get; set; } = new();
        public List<SystemEncounter> Route { get; set; } = new();
        public List<SystemGear> Gear { get; set; } = new();
        public List<SystemReward> Rewards { get; set; } = new();
        public List<SystemAffinity> Affinities { get; set; } = new();
        public SystemOptions Options { get; set; } = new();

        public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
        public SystemScenario Copy() => JsonSerializer.Deserialize<SystemScenario>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
        public void Validate()
        {
            static void Check(bool ok, string issue) { if (!ok) throw new ArgumentException(issue); }
            static bool Bounded(double x, double min, double max) => double.IsFinite(x) && x >= min && x <= max;
            static bool Id(string? x) => !string.IsNullOrWhiteSpace(x) && x.Length <= 80;
            Check(Version == 1, "Unsupported system scenario version.");
            Check(Id(Name) && InitialGold is >= 0 and <= 1000000 && MaxHealth is >= 1 and <= 100000 && Potions is >= 0 and <= 100 && HealAmount is >= 0 and <= 100000 && Bounded(HealBelow,0,1), "Invalid starting player settings.");
            Check(Enemies != null && Route != null && Gear != null && Rewards != null && Affinities != null && Options != null, "Missing scenario tables.");
            Check(Enemies.Count is > 0 and <= 200 && Route.Count is > 0 and <= 200 && Gear.Count is > 0 and <= 200 && Rewards.Count <= 2000 && Affinities.Count <= 2000, "Scenario table limit exceeded or required table empty.");
            Check(Enemies.All(e => e != null && Id(e.Id) && Id(e.Name) && Id(e.Family) && Id(e.Archetype) && Id(e.AttackType) && Bounded(e.Risk,0,1) && Bounded(e.FloorRisk,0,e.Risk) && e.Phases is >= 1 and <= 10 && Bounded(e.PhaseScale,0,10) && Bounded(e.HealthLoss,0,1)), "Invalid enemy definition (risk/health loss must be 0–1, phases 1–10).");
            Check(Enemies.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()==Enemies.Count, "Duplicate enemy ID.");
            var ids = Enemies.Select(e=>e.Id).ToHashSet(StringComparer.Ordinal);
            Check(Route.All(r => r != null && Id(r.Id) && Id(r.Name) && ids.Contains(r.Enemy)), "Invalid encounter or missing enemy ID.");
            Check(Route.Select(r=>r.Id).Distinct(StringComparer.Ordinal).Count()==Route.Count, "Encounter IDs must be unique, even for repeated enemies.");
            Check(Gear.All(g=>g != null && Id(g.Id) && Id(g.Name) && (g.Kind=="Weapon" || g.Kind=="Armor") && Id(g.DamageType) && Id(g.ProtectionType) && g.Price is >=0 and <=1000000 && Bounded(g.Power,.01,1000) && Bounded(g.Protection,0,.95) && Bounded(g.MatchingProtection,0,.95)), "Invalid gear; Kind must be Weapon or Armor.");
            Check(Gear.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()==Gear.Count, "Duplicate gear ID.");
            Check(Gear.Any(g=>g.Id==InitialWeapon && g.Kind=="Weapon") && Gear.Any(g=>g.Id==InitialArmor && g.Kind=="Armor"), "Initial weapon/armor IDs must exist and match their kind.");
            Check(Rewards.All(r=>r!=null && ids.Contains(r.Enemy) && r.Group!=null && Id(r.Resource) && r.Min is >=0 and <=1000000 && r.Max>=r.Min && r.Max<=1000000 && Bounded(r.Chance,0,1) && Bounded(r.Weight,0,1000000) && r.Rolls is >=1 and <=25), "Invalid reward row.");
            foreach(var group in Rewards.Where(r=>r.Group.Length>0).GroupBy(r=>(r.Enemy,r.Group)))
                Check(group.Sum(r=>r.Weight)>0 && group.All(r=>r.Chance==group.First().Chance && r.Rolls==group.First().Rolls && r.Unique==group.First().Unique), "Weighted group rows must share Chance, Rolls and Unique and have a positive total weight: "+group.Key);
            foreach(var r in Rewards.Where(r=>r.Resource.StartsWith("gear:",StringComparison.Ordinal)))
                Check(Gear.Any(g=>"gear:"+g.Id==r.Resource), "Unknown reward gear: "+r.Resource);
            Check(Affinities.All(a=>a!=null && ids.Contains(a.Enemy) && Id(a.DamageType) && Bounded(a.Multiplier,.05,10)), "Invalid affinity row.");
            Check(Affinities.Select(a=>(a.Enemy,a.DamageType)).Distinct().Count()==Affinities.Count,"Duplicate affinity row.");
            Options.Validate();
        }
        public static SystemScenario Demo()
        {
            var s = new SystemScenario();
            s.Enemies.AddRange(new[] {
                new SystemEnemy { Id="guard",Name="Road guard",Family="Humanoid",Archetype="Sword",Risk=.09,FloorRisk=.013,HealthLoss=.12,AttackType="Slash" },
                new SystemEnemy { Id="archer",Name="Cliff archer",Family="Humanoid",Archetype="Ranged",Risk=.13,FloorRisk=.02,HealthLoss=.14,AttackType="Pierce" },
                new SystemEnemy { Id="hound",Name="Ash hound",Family="Beast",Archetype="Fast",Risk=.18,FloorRisk=.025,HealthLoss=.18,AttackType="Slash" },
                new SystemEnemy { Id="warden",Name="Iron warden",Family="Humanoid",Archetype="Armored",Risk=.26,FloorRisk=.04,HealthLoss=.21,AttackType="Blunt",Persistent=true },
                new SystemEnemy { Id="sentinel",Name="Hollow sentinel",Family="Construct",Archetype="Armored",Risk=.35,FloorRisk=.06,HealthLoss=.23,AttackType="Blunt",Persistent=true,Phases=3,PhaseScale=1.28 }
            });
            s.Route.AddRange(new[] { new SystemEncounter{Id="bridge",Name="Broken bridge",Enemy="guard"},new SystemEncounter{Id="cliff",Name="Cliff path",Enemy="archer"},new SystemEncounter{Id="woods",Name="Ash woods",Enemy="hound"},new SystemEncounter{Id="gate",Name="Gatehouse",Enemy="guard"},new SystemEncounter{Id="warden",Name="Warden courtyard · miniboss",Enemy="warden"},new SystemEncounter{Id="stair",Name="Upper stair",Enemy="archer"},new SystemEncounter{Id="hall",Name="Ruined hall",Enemy="hound"},new SystemEncounter{Id="sentinel",Name="Sanctum · boss",Enemy="sentinel"} });
            s.Gear.AddRange(new[] {
                new SystemGear{Id="blade",Name="Travel sword",Kind="Weapon",Power=20,DamageType="Slash",Price=0,ForSale=false},
                new SystemGear{Id="mace",Name="Iron mace",Kind="Weapon",Power=31,DamageType="Blunt",Price=95},
                new SystemGear{Id="spear",Name="Long spear",Kind="Weapon",Power=38,DamageType="Pierce",Price=180},
                new SystemGear{Id="ember",Name="Ember blade",Kind="Weapon",Power=48,DamageType="Fire",Price=325},
                new SystemGear{Id="cloth",Name="Traveler's coat",Kind="Armor",Power=1,Protection=.08,Price=0,ForSale=false},
                new SystemGear{Id="leather",Name="Hardened leather",Kind="Armor",Power=1,Protection=.22,ProtectionType="Slash",MatchingProtection=.12,Price=75},
                new SystemGear{Id="plate",Name="Riveted plate",Kind="Armor",Power=1,Protection=.43,ProtectionType="Blunt",MatchingProtection=.12,Price=220}
            });
            foreach(var enemy in s.Enemies)
            {
                int reward = enemy.Id switch { "guard"=>25,"archer"=>35,"hound"=>45,"warden"=>150,_=>400 };
                s.Rewards.Add(new(){Enemy=enemy.Id,Resource="Gold",Min=reward/2,Max=reward+reward/2});
                s.Rewards.Add(new(){Enemy=enemy.Id,Resource="Shards",Min=1,Max=2,Chance=.35});
                foreach(var (name,weight) in new[]{("Common relic",60d),("Uncommon relic",20d),("Rare relic",15d),("Legendary relic",5d)})
                    s.Rewards.Add(new(){Enemy=enemy.Id,Group="loot",Resource=name,Min=1,Max=1,Chance=.05,Weight=weight});
            }
            foreach(var (enemy,type,m) in new[]{("guard","Slash",1.15),("archer","Pierce",1.2),("hound","Fire",1.6),("warden","Slash",.55),("warden","Blunt",1.5),("warden","Pierce",1.2),("sentinel","Slash",.45),("sentinel","Blunt",1.65),("sentinel","Fire",.7)}) s.Affinities.Add(new(){Enemy=enemy,DamageType=type,Multiplier=m});
            return s;
        }
    }
    public sealed class SystemEnemy
    {
        public string Id {get;set;}="enemy"; public string Name {get;set;}="Enemy"; public string Family {get;set;}="Humanoid"; public string Archetype {get;set;}="Melee";
        public double Risk {get;set;}=.1; public double FloorRisk {get;set;}=.01; public double HealthLoss {get;set;}=.1; public string AttackType {get;set;}="Slash";
        public int Phases {get;set;}=1; public double PhaseScale {get;set;}=1.2; public bool Persistent {get;set;}
    }
    public sealed class SystemEncounter {public string Id{get;set;}="encounter";public string Name{get;set;}="Encounter";public string Enemy{get;set;}="enemy";}
    public sealed class SystemGear
    {
        public string Id{get;set;}="gear";public string Name{get;set;}="Gear";public string Kind{get;set;}="Weapon";public int Price{get;set;}=100;public bool ForSale{get;set;}=true;
        public double Power{get;set;}=20;public string DamageType{get;set;}="Slash";public double Protection{get;set;}=0;public string ProtectionType{get;set;}="Any";public double MatchingProtection{get;set;}
    }
    public sealed class SystemReward
    {
        public string Enemy{get;set;}="enemy";public string Group{get;set;}="";public string Resource{get;set;}="Gold";public int Min{get;set;}=0;public int Max{get;set;}=10;
        public double Chance{get;set;}=1;public double Weight{get;set;}=1;public int Rolls{get;set;}=1;public bool Unique{get;set;}=false;
    }
    public sealed class SystemAffinity {public string Enemy{get;set;}="enemy";public string DamageType{get;set;}="Slash";public double Multiplier{get;set;}=1;}
    public sealed class SystemOptions
    {
        public double Difficulty{get;set;}=1;public double Skill{get;set;}=1;public double Learning{get;set;}=.2;public double GoldScale{get;set;}=1;public double PriceScale{get;set;}=1;
        public string Policy{get;set;}="Balanced";public int MaxDeaths{get;set;}=40;public int MaxEvents{get;set;}=1500;public int Seed{get;set;}=1337;
        public void Validate(){if(!double.IsFinite(Difficulty)||Difficulty<.1||Difficulty>10||!double.IsFinite(Skill)||Skill<.1||Skill>10||!double.IsFinite(Learning)||Learning<0||Learning>2||!double.IsFinite(GoldScale)||GoldScale<0||GoldScale>10||!double.IsFinite(PriceScale)||PriceScale<0||PriceScale>10||MaxDeaths<1||MaxDeaths>200||MaxEvents<1||MaxEvents>10000||!new[]{"Balanced","Prudent","Aggressive","No merchant"}.Contains(Policy))throw new ArgumentException("Invalid simulation settings.");}
    }
    public sealed record SystemTrace(int Event,int Trips,int Position,string EventType,string Detail,long Wallet,long Grave,int Health,int Potions,string Weapon,string Armor,double Risk);
    public sealed record SystemRunResult(bool Completed,int Events,int Trips,int Deaths,int Battles,int Farthest,long GoldEarned,long GoldSpent,long GoldLost,long GoldRecovered,long Wallet,long Grave,int Health,int Potions,string Weapon,string Armor,IReadOnlyDictionary<string,long> Inventory,IReadOnlyList<SystemTrace> Trace);
    public sealed record SystemBatchResult(int Runs,double Completion,double FirstTrip,double MeanDeaths,double MeanBattles,double MeanIncome,double MeanSpent,double MeanLost,double MeanRecovered,double MeanWallet,double MedianDeaths,double P90Deaths,double[] Reach,double[] FirstTripReach,double[] MeanRisk,IReadOnlyDictionary<string,double> MeanLoot);

    public static class SystemSimulation
    {
        public static SystemRunResult Run(SystemScenario s,long seed,bool trace=false,CancellationToken cancel=default)
        {s.Validate();var session=new SystemSession(s,seed,trace);while(!session.Done){cancel.ThrowIfCancellationRequested();session.Step();}return session.Result();}
        public static SystemBatchResult Batch(SystemScenario s,int runs,CancellationToken cancel=default)
        {
            s.Validate();if(runs<1||runs>10000)throw new ArgumentOutOfRangeException(nameof(runs));
            var deaths=new int[runs];var reach=new double[s.Route.Count];var first=new double[reach.Length];var risks=new double[reach.Length];var riskCount=new int[reach.Length];var loot=new Dictionary<string,double>();
            double completed=0,firstTrip=0,battles=0,income=0,spent=0,lost=0,recovered=0,wallet=0;
            for(int i=0;i<runs;i++)
            {
                cancel.ThrowIfCancellationRequested();var session=new SystemSession(s,unchecked((long)s.Options.Seed+ i*1000003L),false);
                while(!session.Done){cancel.ThrowIfCancellationRequested();session.Step();}
                var r=session.Result();if(r.Completed)completed++;if(r.Completed&&r.Trips==1)firstTrip++;deaths[i]=r.Deaths;battles+=r.Battles;income+=r.GoldEarned;spent+=r.GoldSpent;lost+=r.GoldLost;recovered+=r.GoldRecovered;wallet+=r.Wallet;
                for(int j=0;j<reach.Length;j++){if(r.Farthest>j)reach[j]++;if(session.FirstTripFarthest>j)first[j]++;risks[j]+=session.RiskTotals[j];riskCount[j]+=session.RiskCounts[j];}
                foreach(var item in r.Inventory)loot[item.Key]=loot.GetValueOrDefault(item.Key)+item.Value;
            }
            Array.Sort(deaths);return new(runs,completed/runs,firstTrip/runs,deaths.Average(),battles/runs,income/runs,spent/runs,lost/runs,recovered/runs,wallet/runs,deaths[(runs-1)/2],deaths[(int)Math.Ceiling(.9*runs)-1],reach.Select(x=>x/runs).ToArray(),first.Select(x=>x/runs).ToArray(),risks.Select((x,i)=>riskCount[i]==0?0:x/riskCount[i]).ToArray(),loot.ToDictionary(k=>k.Key,k=>k.Value/runs));
        }
        public static double Risk(double raw,double floor,double difficulty,double skill,double weapon,double defense,double health,double learning,double familiarity)
        {
            if(raw<=0)return 0;if(raw>=1)return 1;
            double odds=raw/(1-raw)*difficulty/Math.Max(.05,skill)/Math.Max(.05,weapon)*(1-Math.Clamp(defense,0,.95))/Math.Clamp(health,.10,1);
            double adjusted=odds/(1+odds);double residual=Math.Min(adjusted,floor);
            return Math.Clamp(residual+(adjusted-residual)*Math.Exp(-learning*familiarity),0,1);
        }
        public static Dictionary<string,long> RollRewards(IEnumerable<SystemReward> rules,EconomyDeterministicRandom random,double goldScale=1)
        {
            var result=new Dictionary<string,long>();
            void Add(SystemReward r){long n=(long)(r.Min+Math.Floor(random.NextDouble()*(r.Max-r.Min+1d)));if(r.Resource=="Gold")n=(long)Math.Round(n*goldScale,MidpointRounding.AwayFromZero);if(n>0)result[r.Resource]=result.GetValueOrDefault(r.Resource)+n;}
            foreach(var r in rules.Where(r=>r.Group.Length==0))for(int i=0;i<r.Rolls;i++)if(random.NextDouble()<r.Chance)Add(r);
            foreach(var group in rules.Where(r=>r.Group.Length>0).GroupBy(r=>r.Group))
            {
                var choices=group.Where(r=>r.Weight>0).ToList();var cfg=group.First();
                for(int i=0;i<cfg.Rolls&&choices.Count>0;i++)
                {
                    if(random.NextDouble()>=cfg.Chance)continue;double roll=random.NextDouble()*choices.Sum(r=>r.Weight);var selected=choices[^1];
                    foreach(var item in choices){roll-=item.Weight;if(roll<0){selected=item;break;}}
                    Add(selected);if(cfg.Unique)choices.Remove(selected);
                }
            }
            return result;
        }
    }
    public sealed class SystemSession
    {
        readonly SystemScenario s; readonly EconomyDeterministicRandom rng;readonly bool capture; readonly Dictionary<string,SystemEnemy> enemies;readonly Dictionary<string,SystemGear> gear;readonly Dictionary<string,List<SystemReward>> rewards;readonly Dictionary<(string,string),double> affinity;
        readonly HashSet<string> defeated=new();readonly HashSet<string> owned=new();readonly Dictionary<string,int> known=new();readonly Dictionary<string,long> inventory=new();readonly List<SystemTrace> log=new();
        long wallet,grave,earned,spent,lost,recovered;int graveAt=-1,position=-1,phase,events,trips,deaths,battles,farthest,firstTripFarthest,health,potions,exposure;bool completed,finished,recoveredHere;string weapon,armor;
        public double[] RiskTotals{get;} public int[] RiskCounts{get;} public int FirstTripFarthest=>firstTripFarthest;public bool Done=>finished;public SystemTrace? Last{get;private set;}
        public SystemSession(SystemScenario scenario,long seed,bool captureTrace=true)
        {
            s=scenario;rng=new(seed);capture=captureTrace;enemies=s.Enemies.ToDictionary(e=>e.Id);gear=s.Gear.ToDictionary(g=>g.Id);rewards=s.Rewards.GroupBy(r=>r.Enemy).ToDictionary(g=>g.Key,g=>g.ToList());affinity=s.Affinities.ToDictionary(a=>(a.Enemy,a.DamageType),a=>a.Multiplier);
            wallet=s.InitialGold;weapon=s.InitialWeapon;armor=s.InitialArmor;owned.Add(weapon);owned.Add(armor);health=s.MaxHealth;potions=s.Potions;RiskTotals=new double[s.Route.Count];RiskCounts=new int[s.Route.Count];
        }
        double Damage(SystemGear g,SystemEnemy e)=>g.Power/20*affinity.GetValueOrDefault((e.Id,g.DamageType),1);
        double Protection(SystemGear g,SystemEnemy e)=>Math.Clamp(g.Protection+(g.ProtectionType=="Any"||g.ProtectionType==e.AttackType?g.MatchingProtection:0),0,.95);
        void Record(string kind,string detail,double risk=0){Last=new(events,trips,position+1,kind,detail,wallet,grave,health,potions,gear[weapon].Name,gear[armor].Name,risk);if(capture)log.Add(Last!);}
        double Score(SystemGear g)=>g.Kind=="Weapon"?s.Route.Average(r=>Damage(g,enemies[r.Enemy])):s.Route.Average(r=>Protection(g,enemies[r.Enemy]));
        long Price(SystemGear g)=>(long)Math.Round(g.Price*s.Options.PriceScale,MidpointRounding.AwayFromZero);
        void EquipBest(SystemEnemy? enemy=null)
        {
            // Risk-aware switching uses learned route knowledge; the initial implementation assumes all affinities are known.
            weapon=owned.Select(id=>gear[id]).Where(g=>g.Kind=="Weapon").OrderByDescending(g=>enemy==null?Score(g):Damage(g,enemy)).ThenBy(g=>g.Id,StringComparer.Ordinal).First().Id;
            armor=owned.Select(id=>gear[id]).Where(g=>g.Kind=="Armor").OrderByDescending(g=>enemy==null?Score(g):Protection(g,enemy)).ThenBy(g=>g.Id,StringComparer.Ordinal).First().Id;
        }
        void Hub()
        {
            health=s.MaxHealth;potions=s.Potions;trips++;phase=0;recoveredHere=false;EquipBest();var buys=new List<string>();
            if(s.Options.Policy!="No merchant")
            {
                while(true)
                {
                    var candidates=gear.Values.Where(g=>g.ForSale&&!owned.Contains(g.Id)&&Price(g)<=wallet&&Score(g)>Score(gear[g.Kind=="Weapon"?weapon:armor])+1e-8).ToList();
                    if(candidates.Count==0)break;
                    if(s.Options.Policy=="Aggressive")candidates=candidates.OrderByDescending(g=>Score(g)-Score(gear[g.Kind=="Weapon"?weapon:armor])).ThenByDescending(Price).ToList();
                    else candidates=candidates.OrderByDescending(g=>(Score(g)-Score(gear[g.Kind=="Weapon"?weapon:armor]))/Math.Max(1,Price(g))).ThenBy(Price).ToList();
                    var buy=candidates[0];long cost=Price(buy);wallet-=cost;spent+=cost;owned.Add(buy.Id);buys.Add(buy.Name+" ("+cost+")");EquipBest();
                }
            }
            position=0;Record("Hub",buys.Count==0?"Restock and depart":"Purchased "+string.Join(", ",buys)+"; depart");
        }
        public void Step()
        {
            if(finished)return;events++;
            if(position<0)Hub();
            else if(position>=s.Route.Count){completed=finished=true;Record("Complete","Route cleared");}
            else
            {
                var encounter=s.Route[position];var enemy=enemies[encounter.Enemy];
                if(!recoveredHere&&graveAt==position){wallet+=grave;recovered+=grave;long amount=grave;grave=0;graveAt=-1;recoveredHere=true;Record("Recover",$"Recovered {amount} Gold at {encounter.Name}");}
                else if(enemy.Persistent&&defeated.Contains(encounter.Id)){Advance();Record("Skip",encounter.Name+" remains defeated");}
                else
                {
                    EquipBest(enemy);int local=known.GetValueOrDefault("local:"+encounter.Id+":"+phase),family=known.GetValueOrDefault("family:"+enemy.Family),archetype=known.GetValueOrDefault("archetype:"+enemy.Archetype);
                    double familiarity=local+.20*Math.Log(1+family)+.35*Math.Log(1+archetype)+.15*Math.Log(1+exposure);
                    double raw=Math.Clamp(enemy.Risk*Math.Pow(enemy.PhaseScale,phase),0,1);
                    double risk=SystemSimulation.Risk(raw,enemy.FloorRisk,s.Options.Difficulty,s.Options.Skill,Damage(gear[weapon],enemy),Protection(gear[armor],enemy),(double)health/s.MaxHealth,s.Options.Learning,familiarity);
                    RiskTotals[position]+=risk;RiskCounts[position]++;battles++;exposure++;
                    foreach(string k in new[]{"local:"+encounter.Id+":"+phase,"family:"+enemy.Family,"archetype:"+enemy.Archetype})known[k]=known.GetValueOrDefault(k)+1;
                    if(rng.NextDouble()<risk)
                    {
                        long old=grave;lost+=old;grave=wallet;wallet=0;graveAt=grave>0?position:-1;deaths++;health=0;
                        Record("Death",$"{encounter.Name}, phase {phase+1}; dropped {grave}, destroyed previous {old}",risk);
                        position=-1;phase=0;recoveredHere=false;if(deaths>=s.Options.MaxDeaths)finished=true;
                    }
                    else
                    {
                        health=Math.Max(1,health-(int)Math.Round(s.MaxHealth*enemy.HealthLoss*(1-Protection(gear[armor],enemy))/Math.Max(.5,Math.Sqrt(Damage(gear[weapon],enemy)))));
                        if(potions>0&&(double)health/s.MaxHealth<s.HealBelow){potions--;health=Math.Min(s.MaxHealth,health+s.HealAmount);}
                        phase++;if(phase<enemy.Phases)Record("Phase won",$"{encounter.Name}: phase {phase}/{enemy.Phases}",risk);
                        else
                        {
                            var drops=SystemSimulation.RollRewards(rewards.GetValueOrDefault(enemy.Id)??new(),rng,s.Options.GoldScale);
                            foreach(var (resource,amount) in drops){if(resource=="Gold"){wallet+=amount;earned+=amount;}else{inventory[resource]=inventory.GetValueOrDefault(resource)+amount;if(resource.StartsWith("gear:",StringComparison.Ordinal))owned.Add(resource.Substring(5));}}
                            if(enemy.Persistent)defeated.Add(encounter.Id);string detail=encounter.Name+" cleared"+(drops.Count>0?" · "+string.Join(", ",drops.Select(x=>$"{x.Value} {x.Key}")):" · no loot");
                            Record("Victory",detail,risk);Advance();
                            // A prudent agent may bank a useful purchase, but never retreats immediately after a cleared boss.
                            if(position<s.Route.Count&&s.Options.Policy=="Prudent"&&potions==0&&(double)health/s.MaxHealth<.4&&gear.Values.Any(g=>g.ForSale&&!owned.Contains(g.Id)&&Price(g)<=wallet&&Score(g)>Score(gear[g.Kind=="Weapon"?weapon:armor])+1e-8))
                            {position=-1;Record("Retreat","Return to hub for a useful upgrade");}
                        }
                    }
                }
            }
            if(position>=s.Route.Count){completed=finished=true;}
            if(events>=s.Options.MaxEvents)finished=true;
        }
        void Advance(){position++;phase=0;recoveredHere=false;farthest=Math.Max(farthest,position);if(trips==1)firstTripFarthest=Math.Max(firstTripFarthest,position);}
        public SystemRunResult Result()=>new(completed,events,trips,deaths,battles,farthest,earned,spent,lost,recovered,wallet,grave,health,potions,gear[weapon].Name,gear[armor].Name,new Dictionary<string,long>(inventory),log.ToArray());
    }

    public partial class MainWindow
    {
        SystemSimulatorWindow? _systemWindow;
        private void InitializeSystemSimulator()
        {
            if(ProjectDirtyText.Parent is not Panel panel)return;
            var button=new Button{Content="System simulator…",Margin=new Thickness(10,0,0,0),ToolTip="Edit and simulate encounters, loot, equipment, player learning and run economics"};
            if(TryFindResource("ToolbarButton") is Style style)button.Style=style;
            button.Click+=(_,_)=>{if(_systemWindow!=null){_systemWindow.Activate();return;}_systemWindow=new SystemSimulatorWindow(this);_systemWindow.Closed+=(_,_)=>_systemWindow=null;_systemWindow.Show();};panel.Children.Add(button);
        }
    }

    // WPF presentation; controls deliberately do not execute simulation on the UI thread.
    public sealed class SystemSimulatorWindow : Window
    {
        SystemScenario draft=SystemScenario.Demo(),active=SystemScenario.Demo(); SystemSession? session; SystemBatchResult? last,baseline; CancellationTokenSource? cts;
        readonly DispatcherTimer debounce=new(){Interval=TimeSpan.FromMilliseconds(350)}; int revision; bool loading,closed; string? path;
        readonly Dictionary<string,Slider> sliders=new(); readonly Dictionary<string,TextBlock> values=new(); readonly List<DataGrid> editors=new();
        readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap},metrics=new(){TextWrapping=TextWrapping.Wrap,FontSize=14}, comparison=new(){TextWrapping=TextWrapping.Wrap},runState=new(){TextWrapping=TextWrapping.Wrap,FontSize=14},riskSummary=new(){TextWrapping=TextWrapping.Wrap};
        readonly Canvas reach=new(){MinHeight=215,ClipToBounds=true},learningChart=new(){MinHeight=180,ClipToBounds=true};
        readonly ComboBox policy=new(){ItemsSource=new[]{"Balanced","Prudent","Aggressive","No merchant"}};
        readonly TextBox seed=new(),runs=new(){Text="1000"},deathLimit=new();readonly CheckBox auto=new(){Content="Live preview · 200 runs",IsChecked=true};
        readonly TabControl editTabs=new();readonly DataGrid trace=new(){IsReadOnly=true,AutoGenerateColumns=true,CanUserAddRows=false,CanUserDeleteRows=false};readonly DataGrid loot=new(){IsReadOnly=true,AutoGenerateColumns=true,CanUserAddRows=false};
        readonly TextBlock name=new(){FontSize=21,FontWeight=FontWeights.SemiBold};
        readonly Brush teal=new SolidColorBrush(Color.FromRgb(61,188,171)),blue=new SolidColorBrush(Color.FromRgb(83,155,239)),purple=new SolidColorBrush(Color.FromRgb(168,128,245)),orange=new SolidColorBrush(Color.FromRgb(230,161,75));
        Brush BrushFor(string key,Brush fallback)=>TryFindResource(key) as Brush??fallback;
        Brush TextColor=>BrushFor("TextBrush",Brushes.White);Brush Muted=>BrushFor("MutedTextBrush",Brushes.Gray);
        public SystemSimulatorWindow(MainWindow owner)
        {
            Owner=owner;Title="Graph Calculator · System Simulator";Width=1280;Height=830;MinWidth=860;MinHeight=630;WindowStartupLocation=WindowStartupLocation.CenterOwner;
            Resources.MergedDictionaries.Add(owner.Resources);SetResourceReference(BackgroundProperty,"AppBackgroundBrush");SetResourceReference(ForegroundProperty,"TextBrush");UseLayoutRounding=true;
            var root=new DockPanel{Margin=new Thickness(14)};Content=root;
            var header=new DockPanel{Margin=new Thickness(0,0,0,10)};DockPanel.SetDock(header,Dock.Top);root.Children.Add(header);
            var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};DockPanel.SetDock(actions,Dock.Right);header.Children.Add(actions);
            actions.Children.Add(ButtonFor("Load demo",()=>{draft=SystemScenario.Demo();path=null;RebindDraft();ApplyDraft();}));actions.Children.Add(ButtonFor("Open…",Open));actions.Children.Add(ButtonFor("Save…",Save));actions.Children.Add(ButtonFor("Apply scenario",ApplyDraft));
            header.Children.Add(name);DockPanel.SetDock(status,Dock.Bottom);status.Margin=new Thickness(3,8,3,0);status.Foreground=Muted;root.Children.Add(status);
            var tabs=new TabControl();root.Children.Add(tabs);tabs.Items.Add(new TabItem{Header="Dashboard",Content=BuildDashboard()});tabs.Items.Add(new TabItem{Header="Scenario editor",Content=BuildEditor()});tabs.Items.Add(new TabItem{Header="Single run / event trace",Content=BuildTrace()});
            debounce.Tick+=async(_,_)=>{debounce.Stop();await Simulate(200);};reach.SizeChanged+=(_,_)=>DrawReach();learningChart.SizeChanged+=(_,_)=>DrawLearning();
            RebindDraft();ApplyDraft();Closed+=(_,_)=>{closed=true;revision++;debounce.Stop();cts?.Cancel();};
        }
        Button ButtonFor(string caption,Action action){var b=new Button{Content=caption,Padding=new Thickness(10,5,10,5),Margin=new Thickness(3),MinHeight=29};b.Click+=(_,_)=>{try{action();}catch(Exception ex){status.Text=ex.Message;}};return b;}
        TextBlock Text(string text,double size=12,Brush? color=null)=>new(){Text=text,FontSize=size,Foreground=color??TextColor,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,3)};
        Border Panel(UIElement child)=>new(){Child=child,Background=BrushFor("PanelBackgroundBrush",Brushes.Transparent),BorderBrush=BrushFor("BorderBrush",Brushes.Gray),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(7),Padding=new Thickness(12),Margin=new Thickness(3)};
        StackPanel Stack()=>new(){Orientation=Orientation.Vertical};ScrollViewer Scroll(UIElement content)=>new(){Content=content,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        UIElement BuildDashboard()
        {
            var layout=new Grid();layout.ColumnDefinitions.Add(new(){Width=new GridLength(290)});layout.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
            var settings=Stack();settings.Children.Add(Text("Simulation parameters",17));settings.Children.Add(Text("Live preview updates after you stop moving a slider. The simulator uses common seeds across comparisons.",11,Muted));
            AddSlider(settings,"Difficulty",.2,3,.05);AddSlider(settings,"Player skill",.25,3,.05);AddSlider(settings,"Learning",0,.8,.025);AddSlider(settings,"Gold multiplier",0,3,.05);AddSlider(settings,"Price multiplier",0,3,.05);
            settings.Children.Add(Text("Player policy"));settings.Children.Add(policy);policy.SelectionChanged+=(_,_)=>ParametersChanged();settings.Children.Add(Text("Seed"));settings.Children.Add(seed);settings.Children.Add(Text("Death limit"));settings.Children.Add(deathLimit);
            seed.LostKeyboardFocus+=(_,_)=>ParametersChanged();deathLimit.LostKeyboardFocus+=(_,_)=>ParametersChanged();settings.Children.Add(auto);auto.Checked+=(_,_)=>QueuePreview();auto.Unchecked+=(_,_)=>debounce.Stop();
            settings.Children.Add(Text("Monte Carlo runs (1–10,000)"));settings.Children.Add(runs);var row=new WrapPanel();row.Children.Add(ButtonFor("Run batch",()=>{debounce.Stop();if(!int.TryParse(runs.Text,out int n)||n<1||n>10000){status.Text="Run count must be 1–10,000.";return;}_=Simulate(n);}));row.Children.Add(ButtonFor("Cancel",()=>{revision++;cts?.Cancel();debounce.Stop();status.Text="Simulation cancelled.";}));settings.Children.Add(row);
            settings.Children.Add(ButtonFor("Pin current result as baseline",()=>{if(last==null){status.Text="Run a batch first.";return;}baseline=last;DrawReach();UpdateComparison();}));settings.Children.Add(ButtonFor("Clear comparison",()=>{baseline=null;DrawReach();UpdateComparison();}));settings.Children.Add(ButtonFor("Export batch CSV…",ExportBatch));
            layout.Children.Add(Panel(Scroll(settings)));
            var main=Stack();var summary=Stack();summary.Children.Add(Text("Run outcomes",18));summary.Children.Add(metrics);summary.Children.Add(comparison);main.Children.Add(Panel(summary));
            var chart=Stack();chart.Children.Add(Text("Probability of clearing each encounter",16));chart.Children.Add(Text("Blue: first trip   ·   Teal: eventually cleared   ·   Orange dashed: pinned eventual baseline",11,Muted));chart.Children.Add(reach);main.Children.Add(Panel(chart));
            var curve=Stack();curve.Children.Add(Text("Learning preview · first encounter",16));curve.Children.Add(Text("Predicted risk after repeated exposure using initial gear and full health. This is an analytical preview, not the Monte Carlo result.",11,Muted));curve.Children.Add(learningChart);curve.Children.Add(riskSummary);main.Children.Add(Panel(curve));
            var items=Stack();items.Children.Add(Text("Mean retained loot per agent",16));loot.MaxHeight=165;items.Children.Add(loot);main.Children.Add(Panel(items));var right=Scroll(main);Grid.SetColumn(right,1);layout.Children.Add(right);return layout;
        }
        void AddSlider(StackPanel panel,string title,double min,double max,double tick)
        {
            var row=new DockPanel{Margin=new Thickness(0,11,0,0)};var val=Text("",12,teal);DockPanel.SetDock(val,Dock.Right);row.Children.Add(val);row.Children.Add(Text(title));panel.Children.Add(row);
            var s=new Slider{Minimum=min,Maximum=max,TickFrequency=tick,IsSnapToTickEnabled=true,Margin=new Thickness(0,4,0,2)};sliders[title]=s;values[title]=val;panel.Children.Add(s);s.ValueChanged+=(_,_)=>{val.Text=s.Value.ToString("0.##",CultureInfo.InvariantCulture);ParametersChanged();};
        }
        UIElement BuildEditor(){var content=new DockPanel();var head=Stack();head.Children.Add(Text("Edit the scenario",18));head.Children.Add(Text("Changes are staged. Use Apply scenario to validate and restart. Route order is top-to-bottom. Reward rows with a blank Group roll independently; matching group names roll a shared chance then choose by weight. Gear drops use gear:<ID>.",12,Muted));var buttons=new WrapPanel();buttons.Children.Add(ButtonFor("Apply scenario",ApplyDraft));buttons.Children.Add(ButtonFor("Export reward CSV…",ExportRewards));buttons.Children.Add(ButtonFor("Import reward CSV…",ImportRewards));head.Children.Add(buttons);DockPanel.SetDock(head,Dock.Top);content.Children.Add(head);content.Children.Add(editTabs);return content;}
        void RebindDraft()
        {
            editors.Clear();editTabs.Items.Clear();
            var settings=Stack();settings.Children.Add(Text("Initial player state",16));
            foreach(var (label,property) in new[]{("Scenario name","Name"),("Initial Gold","InitialGold"),("Maximum health","MaxHealth"),("Renewable potions","Potions"),("Healing amount","HealAmount"),("Heal below health fraction (0–1)","HealBelow"),("Starter weapon ID","InitialWeapon"),("Starter armor ID","InitialArmor")})
            {settings.Children.Add(Text(label));var tb=new TextBox{MaxWidth=380,HorizontalAlignment=HorizontalAlignment.Left,MinWidth=240};tb.SetBinding(TextBox.TextProperty,new Binding(property){Source=draft,Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.LostFocus,ValidatesOnExceptions=true});settings.Children.Add(tb);}
            editTabs.Items.Add(new TabItem{Header="Starting state",Content=Scroll(Panel(settings))});
            AddTable("Route",draft.Route,"Ordered encounters. Reuse an Enemy ID; each encounter must have a unique ID.",true);
            AddTable("Enemy types",draft.Enemies,"Risk and FloorRisk are fractions; HealthLoss is a fraction of max health per successful phase. Persistent enemies stay defeated after the player returns to the hub.");
            AddTable("Merchant & gear",draft.Gear,"Kind = Weapon or Armor. Power applies to weapons. Protection and MatchingProtection are reductions (0–0.95). ForSale controls merchant stock.");
            AddTable("Reward tables",draft.Rewards,"Chance is 0–1 per roll; non-empty Group chooses one reward weighted by Weight on each successful roll. Unique = no repeated selection within that activation.");
            AddTable("Affinities",draft.Affinities,"Enemy ID × DamageType → damage multiplier. Missing entries default to 1.");
        }
        void AddTable<T>(string title,List<T> rows,string caption,bool ordered=false) where T:class
        {
            var grid=new DataGrid{ItemsSource=rows,AutoGenerateColumns=true,CanUserAddRows=true,CanUserDeleteRows=true,CanUserSortColumns=!ordered,SelectionMode=DataGridSelectionMode.Single,MinHeight=260,Margin=new Thickness(0,7,0,0)};editors.Add(grid);
            var wrapper=new DockPanel();var top=Stack();top.Children.Add(Text(caption,12,Muted));if(ordered){var b=new WrapPanel();void Move(int direction){grid.CommitEdit(DataGridEditingUnit.Cell,true);grid.CommitEdit(DataGridEditingUnit.Row,true);if(grid.SelectedItem is not T selected)return;int i=rows.IndexOf(selected),j=i+direction;if(i<0||j<0||j>=rows.Count)return;(rows[i],rows[j])=(rows[j],rows[i]);grid.Items.Refresh();grid.SelectedItem=selected;}b.Children.Add(ButtonFor("Move up",()=>Move(-1)));b.Children.Add(ButtonFor("Move down",()=>Move(1)));top.Children.Add(b);}DockPanel.SetDock(top,Dock.Top);wrapper.Children.Add(top);wrapper.Children.Add(grid);editTabs.Items.Add(new TabItem{Header=title,Content=wrapper});
        }
        UIElement BuildTrace()
        {
            var content=new DockPanel();var top=Stack();top.Children.Add(Text("Follow one agent",18));top.Children.Add(Text("Step through atomic encounters and hub actions. The manual trace uses a snapshot of the active scenario and seed.",12,Muted));var buttons=new WrapPanel();buttons.Children.Add(ButtonFor("Reset agent",ResetSession));buttons.Children.Add(ButtonFor("Next event",()=>{if(session==null)ResetSession();session!.Step();RefreshTrace();}));buttons.Children.Add(ButtonFor("Finish run",()=>{if(session==null)ResetSession();while(!session!.Done)session.Step();RefreshTrace();}));buttons.Children.Add(ButtonFor("Export trace CSV…",ExportTrace));top.Children.Add(buttons);top.Children.Add(runState);DockPanel.SetDock(top,Dock.Top);content.Children.Add(top);content.Children.Add(trace);return content;
        }
        void ApplyDraft()
        {
            foreach(var grid in editors){if(!grid.CommitEdit(DataGridEditingUnit.Cell,true)||!grid.CommitEdit(DataGridEditingUnit.Row,true))throw new ArgumentException("Finish the invalid table edit first.");}
            draft.Validate();active=draft.Copy();name.Text=active.Name+" · System Simulator";loading=true;
            var o=active.Options;sliders["Difficulty"].Value=o.Difficulty;sliders["Player skill"].Value=o.Skill;sliders["Learning"].Value=o.Learning;sliders["Gold multiplier"].Value=o.GoldScale;sliders["Price multiplier"].Value=o.PriceScale;policy.SelectedItem=o.Policy;seed.Text=o.Seed.ToString(CultureInfo.InvariantCulture);deathLimit.Text=o.MaxDeaths.ToString(CultureInfo.InvariantCulture);loading=false;
            // Do not silently clamp imported scenario settings to a narrower slider range.
            foreach(var (key,val) in new[]{("Difficulty",o.Difficulty),("Player skill",o.Skill),("Learning",o.Learning),("Gold multiplier",o.GoldScale),("Price multiplier",o.PriceScale)}){var slider=sliders[key];loading=true;slider.Minimum=Math.Min(slider.Minimum,val);slider.Maximum=Math.Max(slider.Maximum,val);slider.Value=val;values[key].Text=val.ToString("0.##",CultureInfo.InvariantCulture);loading=false;}
            last=null;baseline=null;metrics.Text="No batch result yet.";comparison.Text="";loot.ItemsSource=null;ResetSession();DrawReach();DrawLearning();QueuePreview();status.Text="Scenario applied · "+active.Route.Count+" encounters · "+active.Rewards.Count+" reward rows. "+(auto.IsChecked==true?"Calculating preview…":"Run a batch when ready.");
        }
        bool ReadOptions()
        {
            if(!int.TryParse(seed.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out int n)||!int.TryParse(deathLimit.Text,out int deaths)||deaths<1||deaths>200){status.Text="Seed must be an integer; death limit 1–200.";return false;}
            var o=active.Options;o.Difficulty=sliders["Difficulty"].Value;o.Skill=sliders["Player skill"].Value;o.Learning=sliders["Learning"].Value;o.GoldScale=sliders["Gold multiplier"].Value;o.PriceScale=sliders["Price multiplier"].Value;o.Policy=policy.SelectedItem as string??"Balanced";o.Seed=n;o.MaxDeaths=deaths;draft.Options=new SystemOptions{Difficulty=o.Difficulty,Skill=o.Skill,Learning=o.Learning,GoldScale=o.GoldScale,PriceScale=o.PriceScale,Policy=o.Policy,Seed=o.Seed,MaxDeaths=o.MaxDeaths,MaxEvents=o.MaxEvents};return true;
        }
        void ParametersChanged(){if(loading||closed)return;if(!ReadOptions())return;session=null;runState.Text="Parameters changed · reset or step to start a new agent.";trace.ItemsSource=null;DrawLearning();QueuePreview();}
        void QueuePreview(){if(loading||closed)return;revision++;cts?.Cancel();debounce.Stop();if(auto.IsChecked==true)debounce.Start();}
        async Task Simulate(int count)
        {
            if(closed||!ReadOptions())return;var model=active.Copy();try{model.Validate();}catch(Exception ex){status.Text=ex.Message;return;}
            cts?.Cancel();var tokenSource=new CancellationTokenSource();cts=tokenSource;int id=++revision;status.Text=$"Simulating {count:N0} agents…";
            try{var result=await Task.Run(()=>SystemSimulation.Batch(model,count,tokenSource.Token),tokenSource.Token);if(closed||id!=revision)return;last=result;ShowBatch(result);status.Text=$"{count:N0} agents · seed {model.Options.Seed} · complete or capped at {model.Options.MaxDeaths} deaths / {model.Options.MaxEvents} events.";}
            catch(OperationCanceledException){if(!closed&&id==revision)status.Text="Simulation cancelled.";}catch(Exception ex){if(!closed&&id==revision)status.Text="Simulation failed: "+ex.Message;}finally{if(ReferenceEquals(cts,tokenSource))cts=null;tokenSource.Dispose();}
        }
        void ShowBatch(SystemBatchResult r)
        {
            metrics.Text=$"Completion {r.Completion:P1}   ·   First trip {r.FirstTrip:P1}   ·   Mean deaths {r.MeanDeaths:0.00}\nMedian / P90 deaths {r.MedianDeaths:0} / {r.P90Deaths:0}   ·   Mean phase battles {r.MeanBattles:0.0}\nGold per agent: earned {r.MeanIncome:0.0} · spent {r.MeanSpent:0.0} · lost forever {r.MeanLost:0.0} · recovered {r.MeanRecovered:0.0} · wallet {r.MeanWallet:0.0}";
            loot.ItemsSource=r.MeanLoot.OrderByDescending(x=>x.Value).Select(x=>new{Resource=x.Key,Mean=Math.Round(x.Value,3)}).ToList();UpdateComparison();DrawReach();
        }
        void UpdateComparison(){comparison.Text=last==null||baseline==null?"":$"Against pinned baseline ({baseline.Runs:N0} runs): completion {(last.Completion-baseline.Completion)*100:+0.0;-0.0;0.0} pp · deaths {last.MeanDeaths-baseline.MeanDeaths:+0.00;-0.00;0.00} · lost Gold {last.MeanLost-baseline.MeanLost:+0.0;-0.0;0.0}";}
        void DrawAxes(Canvas canvas,int count,Func<int,string> label)
        {
            canvas.Children.Clear();double w=canvas.ActualWidth,h=canvas.ActualHeight;if(w<100||h<80)return;double width=w-68,height=h-43;
            for(int i=0;i<=4;i++){double y=10+height*(1-i/4d);var line=new Line{X1=45,X2=w-23,Y1=y,Y2=y,Stroke=BrushFor("GridLineBrush",Brushes.Gray),StrokeThickness=1};canvas.Children.Add(line);var l=Text((25*i)+"%",10,Muted);l.Margin=new Thickness(0);Canvas.SetLeft(l,1);Canvas.SetTop(l,y-7);canvas.Children.Add(l);}
            int step=Math.Max(1,(int)Math.Ceiling(count/10d));for(int i=0;i<count;i+=step){var l=Text(label(i),10,Muted);l.Margin=new Thickness(0);Canvas.SetLeft(l,42+(count==1?width/2:width*i/(count-1)));Canvas.SetTop(l,h-23);canvas.Children.Add(l);}
        }
        void Plot(Canvas c,IReadOnlyList<double> data,Brush color,bool dashed=false,Func<int,string>? label=null)
        {
            if(data.Count==0||c.ActualWidth<100||c.ActualHeight<80)return;double w=c.ActualWidth-68,h=c.ActualHeight-43;var line=new Polyline{Stroke=color,StrokeThickness=2.2};if(dashed)line.StrokeDashArray=new DoubleCollection{4,3};
            for(int i=0;i<data.Count;i++){double x=45+(data.Count==1?w/2:w*i/(data.Count-1)),y=10+h*(1-Math.Clamp(data[i],0,1));line.Points.Add(new Point(x,y));var p=new Ellipse{Width=7,Height=7,Fill=color,ToolTip=(label?.Invoke(i)??("Point "+(i+1)))+": "+data[i].ToString("P2")};Canvas.SetLeft(p,x-3.5);Canvas.SetTop(p,y-3.5);c.Children.Add(p);}c.Children.Insert(0,line);
        }
        void DrawReach(){DrawAxes(reach,active.Route.Count,i=>(i+1).ToString());if(last==null)return;string Label(int i)=>active.Route[i].Name;Plot(reach,last.FirstTripReach,blue,label:Label);Plot(reach,last.Reach,teal,label:Label);if(baseline!=null&&baseline.Reach.Length==active.Route.Count)Plot(reach,baseline.Reach,orange,true,Label);}
        void DrawLearning()
        {
            if(active.Route.Count==0)return;var enemy=active.Enemies.FirstOrDefault(e=>e.Id==active.Route[0].Enemy);if(enemy==null)return;var weapon=active.Gear.First(g=>g.Id==active.InitialWeapon);var armor=active.Gear.First(g=>g.Id==active.InitialArmor);double affinity=active.Affinities.FirstOrDefault(a=>a.Enemy==enemy.Id&&a.DamageType==weapon.DamageType)?.Multiplier??1;double defense=armor.Protection+(armor.ProtectionType=="Any"||armor.ProtectionType==enemy.AttackType?armor.MatchingProtection:0);var o=active.Options;
            double[] data=Enumerable.Range(0,31).Select(n=>SystemSimulation.Risk(enemy.Risk,enemy.FloorRisk,o.Difficulty,o.Skill,weapon.Power/20*affinity,defense,1,o.Learning,n+.7*Math.Log(1+n))).ToArray();DrawAxes(learningChart,data.Length,i=>i.ToString());Plot(learningChart,data,purple,label:i=>$"{i} prior exposures");riskSummary.Text=$"{enemy.Name}: initial {data[0]:P1} · after 5 attempts {data[5]:P1} · after 20 {data[20]:P1}";
        }
        void ResetSession(){session=new SystemSession(active.Copy(),active.Options.Seed);RefreshTrace();}
        void RefreshTrace(){if(session==null)return;var r=session.Result();trace.ItemsSource=r.Trace;runState.Text=$"{(session.Done?(r.Completed?"CLEARED":"LIMIT REACHED"):"IN PROGRESS")} · trips {r.Trips} · deaths {r.Deaths} · wallet {r.Wallet} · grave {r.Grave} · permanently lost {r.GoldLost}\n{r.Weapon} / {r.Armor} · Health {r.Health} · Potions {r.Potions}\n"+string.Join(", ",r.Inventory.Select(x=>$"{x.Key}: {x.Value}"));if(r.Trace.Count>0)trace.ScrollIntoView(r.Trace[^1]);}
        void Open(){var d=new OpenFileDialog{Filter="System scenario (*.gcsystem.json)|*.gcsystem.json|JSON (*.json)|*.json"};if(d.ShowDialog(this)!=true)return;var next=JsonSerializer.Deserialize<SystemScenario>(File.ReadAllText(d.FileName),SystemScenario.JsonOptions)??throw new ArgumentException("Empty scenario.");next.Validate();draft=next;path=d.FileName;RebindDraft();ApplyDraft();}
        void Save(){foreach(var g in editors){if(!g.CommitEdit(DataGridEditingUnit.Cell,true)||!g.CommitEdit(DataGridEditingUnit.Row,true))throw new ArgumentException("Finish invalid edit first.");}draft.Validate();var d=new SaveFileDialog{Filter="System scenario (*.gcsystem.json)|*.gcsystem.json",FileName=path==null?"ashen-pass.gcsystem.json":System.IO.Path.GetFileName(path),AddExtension=true,DefaultExt=".gcsystem.json"};if(d.ShowDialog(this)!=true)return;File.WriteAllText(d.FileName,JsonSerializer.Serialize(draft,SystemScenario.JsonOptions));path=d.FileName;status.Text="Scenario saved: "+d.FileName;}
        static string Csv(object? x)=>"\""+(Convert.ToString(x,CultureInfo.InvariantCulture)??"").Replace("\"","\"\"")+"\"";
        static string Line(params object?[] fields)=>string.Join(",",fields.Select(Csv));
        void WriteCsv(string suggested,IEnumerable<string> lines){var d=new SaveFileDialog{Filter="CSV (*.csv)|*.csv",DefaultExt=".csv",FileName=suggested};if(d.ShowDialog(this)==true){File.WriteAllLines(d.FileName,lines);status.Text="Exported "+d.FileName;}}
        void ExportTrace(){if(session==null)return;var r=session.Result();WriteCsv("run-trace.csv",new[]{Line("Event","Trip","Position","Type","Detail","Wallet","Grave","Health","Potions","Weapon","Armor","Risk")}.Concat(r.Trace.Select(x=>Line(x.Event,x.Trips,x.Position,x.EventType,x.Detail,x.Wallet,x.Grave,x.Health,x.Potions,x.Weapon,x.Armor,x.Risk))));}
        void ExportBatch(){if(last==null){status.Text="Run a batch first.";return;}var r=last;WriteCsv("system-batch.csv",new[]{Line("Metric","Value"),Line("Runs",r.Runs),Line("Completion",r.Completion),Line("First trip",r.FirstTrip),Line("Mean deaths",r.MeanDeaths),Line("Median deaths",r.MedianDeaths),Line("P90 deaths",r.P90Deaths),Line("Mean battles",r.MeanBattles),Line("Mean gold earned",r.MeanIncome),Line("Mean gold spent",r.MeanSpent),Line("Mean gold lost",r.MeanLost),Line("Mean gold recovered",r.MeanRecovered),Line("Mean wallet",r.MeanWallet)}.Concat(active.Route.SelectMany((e,i)=>new[]{Line("Eventually cleared: "+e.Name,r.Reach[i]),Line("First trip cleared: "+e.Name,r.FirstTripReach[i]),Line("Mean conditional risk: "+e.Name,r.MeanRisk[i])})).Concat(r.MeanLoot.Select(x=>Line("Loot: "+x.Key,x.Value))));}
        void ExportRewards(){foreach(var g in editors){g.CommitEdit(DataGridEditingUnit.Cell,true);g.CommitEdit(DataGridEditingUnit.Row,true);}WriteCsv("reward-table.csv",new[]{Line("Enemy","Group","Resource","Min","Max","Chance","Weight","Rolls","Unique")}.Concat(draft.Rewards.Select(r=>Line(r.Enemy,r.Group,r.Resource,r.Min,r.Max,r.Chance,r.Weight,r.Rolls,r.Unique))));}
        static List<string[]> ParseCsv(string text)
        {
            var rows=new List<string[]>();var row=new List<string>();var field=new System.Text.StringBuilder();bool quoted=false;
            for(int i=0;i<text.Length;i++){char ch=text[i];if(ch=='\"'){if(quoted&&i+1<text.Length&&text[i+1]=='\"'){field.Append(ch);i++;}else quoted=!quoted;}else if(!quoted&&ch==','){row.Add(field.ToString());field.Clear();}else if(!quoted&&(ch=='\r'||ch=='\n')){if(ch=='\r'&&i+1<text.Length&&text[i+1]=='\n')i++;row.Add(field.ToString());field.Clear();if(row.Any(x=>x.Length>0))rows.Add(row.ToArray());row.Clear();}else field.Append(ch);}if(quoted)throw new FormatException("Unclosed CSV quote.");row.Add(field.ToString());if(row.Any(x=>x.Length>0))rows.Add(row.ToArray());return rows;
        }
        void ImportRewards(){var d=new OpenFileDialog{Filter="CSV (*.csv)|*.csv"};if(d.ShowDialog(this)!=true)return;var rows=ParseCsv(File.ReadAllText(d.FileName));if(rows.Count==0||!rows[0].SequenceEqual(new[]{"Enemy","Group","Resource","Min","Max","Chance","Weight","Rolls","Unique"}))throw new FormatException("Use the exported reward CSV column order.");var next=new List<SystemReward>();foreach(var x in rows.Skip(1)){if(x.Length!=9)throw new FormatException("Expected nine reward columns.");next.Add(new(){Enemy=x[0],Group=x[1],Resource=x[2],Min=int.Parse(x[3],CultureInfo.InvariantCulture),Max=int.Parse(x[4],CultureInfo.InvariantCulture),Chance=double.Parse(x[5],CultureInfo.InvariantCulture),Weight=double.Parse(x[6],CultureInfo.InvariantCulture),Rolls=int.Parse(x[7],CultureInfo.InvariantCulture),Unique=bool.Parse(x[8])});}var copy=draft.Copy();copy.Rewards=next;copy.Validate();draft.Rewards=next;RebindDraft();status.Text="Imported reward table · Apply scenario to activate.";}
    }
}
