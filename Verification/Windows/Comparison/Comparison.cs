using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Diagnostics;
using System.Runtime.InteropServices;
#if WITH_AAF
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using PolicyProbe;
#endif

[assembly:System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]

public sealed class Comparison : IBarotraumaPlugin
{
    private readonly Harmony patches=new("AAF.Trial.CostComparison");
    private static Comparison active;
    private readonly List<AICharacter> crew=[];
    private readonly List<Item> panels=[];
    private readonly List<RangedWeapon> guns=[];
    private Hull[] varying;
    private string tag,mode;
    private int stage,step,warmup;
    private float time;
    private Sample[] data;
    private int shots,ai;
    private long map,actors,gameStart,allocated;
    private Exception failure;
    private readonly record struct Sample(long Start,long Duration,long Map,long Characters,long Bytes,int Shots,int Native,int InRange);
#if WITH_AAF
    private readonly Recorder recorder=new();
    private readonly List<IAgentHandle> handles=[];
    private int frames,readings;
#endif
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
    private static void Log(string line)=>File.AppendAllText("trial.log",line+"\n");

    public void Init() => Log("INIT");
    public void Dispose() { active=null; patches.UnpatchSelf(); }
    public void OnContentLoaded()
    {
        var args=File.ReadAllText("perceptioncost.txt").Trim().Split(' ');
        tag=Path.GetFileName(args[1]);
        mode=File.ReadAllText("compare.txt").Trim();
        warmup=int.Parse(args[2]);
        data=new Sample[int.Parse(args[3])];
        GameMain.waitForKeyHit=false;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
    }

    private void Tick(float dt)
    {
        if (stage<0) return;
        try
        {
            if (DebugConsole.IsOpen || DebugConsole.Paused) DebugConsole.IsOpen=DebugConsole.Paused=false;
            if (stage>=2 && GUI.PauseMenuOpen) GUI.TogglePauseMenu();
            time+=dt;
            if (stage==0 && Screen.Selected==GameMain.MainMenuScreen && time>1)
            {
                stage++;time=0;
                var sub=SubmarineInfo.SavedSubmarines.First(x=>x.Name=="AAF-PFO-NavLab");
                GameMain.SubEditorScreen.Select(false,false);
                GameMain.SubEditorScreen.LoadSub(sub);
            }
            else if(stage==1 && time>1)
            {
                stage++;time=0;
                AccessTools.Method(typeof(SubEditorScreen),"TestSubmarine").Invoke(GameMain.SubEditorScreen,[null,null]);
            }
            else if(stage==2 && time>3)
            {
                stage++;
                Begin();
            }
            else if(stage==3)
            {
                if (failure!=null) throw failure;
#if WITH_AAF
                while(recorder.Frames.TryDequeue(out var frame))
                {
                    frames++;
                    readings+=frame.Readings.Length;
                }
#endif
                if(step>=data.Length) Finish();
                else Prepare();
            }
        }
        catch(Exception e) { active=null;stage=-1;Log("ERROR "+e); }
    }

    private void Begin()
    {
        bool loaded=AppDomain.CurrentDomain.GetAssemblies().Any(a=>a.GetName().Name=="AdvancedAIFrameworkClient");
        Log($"RUNMODE {mode} AAF={loaded}");
#if WITH_AAF
        if (!loaded || mode!="On") throw new Exception("Expected AAF");
#else
        if (loaded || mode is not ("Native" or "Fixed")) throw new Exception("Expected unloaded AAF");
#endif
        var sub=Submarine.MainSub;
        sub.PhysicsBody.BodyType=FarseerPhysics.BodyType.Static;
        var origin=Hull.HullList.First(h=>h.Submarine==sub && h.RoomName.StartsWith("B ")).WorldPosition-new Vector2(0,128);
        crew.Add(Character.CharacterList.OfType<AICharacter>().Where(c=>c.IsOnPlayerTeam &&
            c!=Character.Controlled && c.AIController is HumanAIController).OrderByDescending(c=>c.IsSecurity).First());
        while(crew.Count<32)
        {
            var bot=(AICharacter)Character.Create(crew[0].SpeciesName,origin+new Vector2(0,366),
                "observer-"+crew.Count,createNetworkEvent:false,spawnInitialItems:false);
            bot.SetOriginalTeamAndChangeTeam(crew[0].TeamID,true);
            crew.Add(bot);
        }
        for(int i=0;i<crew.Count;i++)
        {
            var actor=crew[i];
            actor.TeleportTo(origin+new Vector2(-420+55*(i%16),366-256*(i/16)));
            actor.AnimController.Collider.ResetDynamics();
#if WITH_AAF
            if (!CharacterPolicies.TryBind("cost",actor,new CharacterAgent(actor),recorder,new(),out var handle,out var error))
                throw new Exception("Bind "+error);
            handles.Add(handle);
#endif
        }
        varying=Hull.HullList.Where(h=>h.Submarine==sub && h.RoomName.StartsWith("Annex "))
            .OrderBy(h=>h.RoomName,StringComparer.Ordinal).Take(16).ToArray();
        int rooms=Hull.HullList.Count(h=>h.Submarine==sub && !h.Removed);
        int boxes=Item.ItemList.Count(i=>i.Submarine==sub && i.CurrentHull?.RoomName.StartsWith("Annex ")==true &&
            i.Prefab.Identifier=="junctionbox");
        if (rooms!=557 || boxes!=2048 || varying.Length!=16) throw new Exception("Map load");
        foreach(var actor in crew)
        {
            var panel=New("statusmonitor",actor);
            panel.GetComponent<Holdable>()?.AttachToWall();
            var display=panel.GetComponent<MiniMap>();
            display.RequireWaterDetectors=display.RequireOxygenDetectors=false;
            if(panel.GetComponent<Repairable>() is {} repairable) repairable.DeteriorationSpeed=0;
            panels.Add(panel);
        }
        for(int i=0;i<8;i++)
        {
            var actor=crew[2*i];
            foreach(var held in actor.HeldItems.ToArray()) held.Drop(actor);
            var item=New("revolver",actor);
            var gun=item.GetComponent<RangedWeapon>();
            gun.Reload=gun.ReloadSkillRequirement=0;
            if(!actor.Inventory.TryPutItem(item,actor,[InvSlotType.RightHand],false))
                throw new Exception("Equip");
            guns.Add(gun);
        }
        void Hook(Type type,string name,string before,string after=null)
            =>patches.Patch(AccessTools.Method(type,name),
                prefix:new HarmonyMethod(typeof(Comparison),before),
                postfix:after==null?null:new HarmonyMethod(typeof(Comparison),after));
        Hook(typeof(GameScreen),"Update",nameof(Start),nameof(End));
        Hook(typeof(MapEntity),"UpdateAll",nameof(Clock),nameof(MapEnd));
        Hook(typeof(Character),"UpdateAll",nameof(Clock),nameof(ActorEnd));
        Hook(typeof(HumanAIController),"Update",nameof(Native));
        step=-warmup;
        Prepare();
        File.WriteAllText(Path.Combine("..",tag+".thread"),GetCurrentThreadId().ToString());
        Log($"CLOCK thread={GetCurrentThreadId()} hz={Stopwatch.Frequency} rooms={rooms} boxes={boxes} steps={data.Length} crew={crew.Count}");
        active=this;
    }
    private static Item New(string name,Character actor)=>
        new(ItemPrefab.Prefabs[name.ToIdentifier()],actor.Position+new Vector2(12,0),actor.Submarine);

    private void Prepare()
    {
        for (int i=0;i<crew.Count;i++)
        {
            if(crew[i].CurrentHull is {} room) room.Oxygen=room.Volume;
            crew[i].SelectedItem=panels[i];
            var display=panels[i].GetComponent<MiniMap>();
            display.PoweredByTinkering=step>=30 && !(i==0 && step%300 is >=150 and <168);
            if(!display.PoweredByTinkering) display.Voltage=0;
        }
        foreach(var room in varying) room.OxygenPercentage=20+(step%40+40)%40;
    }

    private void Fire()
    {
        for (int i=0;i<guns.Count;i++)
        {
            var actor=crew[2*i];
            var gun=guns[i];
            var round=New("revolverround",actor);
            var projectile=round.GetComponent<Projectile>();
            projectile.Hitscan=false;
            if(!gun.Item.OwnInventory.TryPutItem(round,actor,createNetworkEvent:false)) throw new Exception("Reload");
            actor.SetInput(InputType.Aim,false,true);
            if(!gun.Use(1f/60,actor) || gun.LastProjectile!=projectile || projectile.User!=actor)
                throw new Exception($"Launch {step}/{i}");
            round.Remove();
            shots++;
        }
    }

    private static bool Native(HumanAIController __instance)
    {
        var c=active;
        if(c==null || !c.crew.Contains(__instance.Character)) return true;
        if(c.mode=="Fixed") return false;
        c.ai++;
        return true;
    }
    private static void Clock(out long __state)=>__state=Stopwatch.GetTimestamp();
    private static void MapEnd(long __state)
    {
        if(active!=null) active.map+=Stopwatch.GetTimestamp()-__state;
    }
    private static void ActorEnd(long __state)
    {
        if(active!=null) active.actors+=Stopwatch.GetTimestamp()-__state;
    }
    private static void Start()
    {
        var c=active;
        if(c==null || c.step>=c.data.Length) return;
        c.shots=c.ai=0;
        c.map=c.actors=0;
        c.allocated=GC.GetAllocatedBytesForCurrentThread();
        c.gameStart=Stopwatch.GetTimestamp();
        if(c.step%4==0)
            try { c.Fire(); } catch(Exception e){ c.failure=e; }
    }
    private static void End()
    {
        long end=Stopwatch.GetTimestamp();
        var c=active;
        if(c==null || c.step>=c.data.Length) return;
        if(c.step>=0)
        {
            long bytes=GC.GetAllocatedBytesForCurrentThread()-c.allocated;
            int range=0;
            for(int i=0;i<c.crew.Count;i++)
                if (Vector2.DistanceSquared(c.crew[i].WorldPosition,c.panels[i].WorldPosition)<150*150) range++;
            c.data[c.step]=new(c.gameStart,end-c.gameStart,c.map,c.actors,bytes,c.shots,c.ai,range);
        }
        c.step++;
    }
    private void Finish()
    {
        active=null;
        stage=-1;
        int total=data.Sum(x=>x.Shots);
        if(total!=data.Length*2 || data.Any(x=>x.Map<=0 || x.Characters<=0) ||
            crew.Any(c=>c.Removed || c.IsDead)) throw new Exception("Invalid fixture");
        Log($"MEASURE shots={total} ai={data.Sum(x=>x.Native)} range={data.Average(x=>x.InRange):F1}");
#if WITH_AAF
        Log($"AAF frames={frames} readings={readings} errors={handles.Sum(h=>h.Metrics.Failures)} skipped={handles.Sum(h=>h.Metrics.Skipped)}");
        if(frames==0 || readings==0 || handles.Any(h=>h.Metrics.Failures!=0 || h.Metrics.Timeouts!=0)) throw new Exception("Binding failed");
        foreach(var h in handles)h.Dispose();
#endif
        using(var f=new StreamWriter(Path.Combine("..",tag+"-compare.csv")))
        {
            f.WriteLine("step,qpc,duration,map,actors,bytes,shots,ai,range");
            int i=0;
            foreach(var r in data)
                f.WriteLine($"{++i},{r.Start},{r.Duration},{r.Map},{r.Characters},{r.Bytes},{r.Shots},{r.Native},{r.InRange}");
        }
        Log("DONE perceptioncost");
    }
}
