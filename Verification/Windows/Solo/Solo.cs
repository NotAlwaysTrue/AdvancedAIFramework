using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using PathFindingOverhaul;
using System.Runtime.Loader;
using Vector2=System.Numerics.Vector2;
[assembly:System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]

public sealed class Solo : IBarotraumaPlugin
{
    static void Log(string line) => File.AppendAllText("trial.log",line+"\n");
    int step;
    float time;
    IDisposable session;
    Task query;
    public void Init()
    {
        AssemblyLoadContext.GetLoadContext(typeof(Solo).Assembly).Resolving+=(c,n)=>
            n.Name is "PathFindingOverhaulClient" or "PathFindingOverhaul.Core" ?
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name==n.Name) : null;
    }
    public void Dispose()=>session?.Dispose();
    public void OnContentLoaded()
    {
        GameMain.waitForKeyHit=false;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
    }
    void Tick(float dt)
    {
        time+=dt;
        if(step<0)return;
        try {
            if(step==0 && Screen.Selected==GameMain.MainMenuScreen && time>1)
            {
                var info=SubmarineInfo.SavedSubmarines.First(i=>i.Name=="AAF-PFO-NavLab");
                GameMain.SubEditorScreen.Select(false,false);
                GameMain.SubEditorScreen.LoadSub(info);
                step++;time=0;
            }
            else if(step==1 && time>1)
            {
                AccessTools.Method(typeof(SubEditorScreen),"TestSubmarine").Invoke(GameMain.SubEditorScreen,[null,null]);
                step++;time=0;
            }
            else if(step==2 && time>3)
            {
                if(AppDomain.CurrentDomain.GetAssemblies().Any(a=>a.GetName().Name=="AdvancedAIFrameworkClient"))
                    throw new Exception("AAF loaded");
                Submarine.LockX=Submarine.LockY=true;
                session=NavMeshQuery.OpenSession();
                Log($"SOLO AAF=false PFO={typeof(NavMeshQuery).Assembly.GetName()} Core={typeof(QuerySnapshot).Assembly.GetName()}");
                step++;time=0;
            }
            else if(step==3 && time>1)
            {
                var h=Hull.HullList.First(h=>h.Submarine==Submarine.MainSub && h.RoomName.StartsWith("B "));
                ProxyCheck();
                query=Check(new(h.WorldPosition.X,h.WorldPosition.Y-18));
                step++;
            }
            else if(step==4 && query.IsCompleted)
            {
                query.GetAwaiter().GetResult();
                session.Dispose();
                step=-1;Log("DONE standalone");
            }
        }catch(Exception ex){step=-1;Log("ERROR "+ex);}
    }

    static void ProxyCheck()
    {
        var world=GameMain.World;
        var origin=Submarine.MainSub.SimPosition;
        var center=origin+new Microsoft.Xna.Framework.Vector2(100,100);
        var fast=world.CreateBody(center,0,FarseerPhysics.BodyType.Dynamic,false);
        try
        {
            var fixture=fast.CreateFixture(new FarseerPhysics.Collision.Shapes.CircleShape(.5f,1),FarseerPhysics.Dynamics.Category.Cat1,FarseerPhysics.Dynamics.Category.All);
            fast.LinearVelocity=new(-120,0);
            var pad=AccessTools.Method(typeof(VesselNavigation),"Reach");
            bool Found(float other)
            {
                float reach=(float)pad.Invoke(null,new object[]{200f,other,1f,0f});
                var extent=new Microsoft.Xna.Framework.Vector2(FarseerPhysics.ConvertUnits.ToSimUnits(reach));
                var start=center-new Microsoft.Xna.Framework.Vector2(100,0);
                var bounds=new FarseerPhysics.Collision.AABB(start-extent,start+extent);
                bool found=false;
                world.QueryAABB(f=>{if(f==fixture)found=true;return true;},ref bounds);
                return found;
            }
            bool narrow=Found(0), wide=Found(FarseerPhysics.ConvertUnits.ToDisplayUnits(fast.LinearVelocity.Length()));
            Log($"PROXY PFO-23 speed={fast.LinearVelocity.Length()} distance=100 narrow={narrow} swept={wide}");
            if(narrow || !wide)throw new Exception("Fast fixture not isolated");
        }
        finally {world.Remove(fast);}
    }
    static async Task Check(Vector2 at)
    {
        var actor=new NavQueryProfile(NavQueryType.Humanoid){Width=20,Height=60,CanWalk=true,CanSwim=true,
            CanInteract=true,CanOpenDoors=true,CanClimb=true,CanUseButtons=true,InteractionRange=150,Species="human"};
        var request=new NavQueryRequest(NavQueryKind.FindPath,actor,at-new Vector2(276,0),at+new Vector2(234,0));
        var online=NavMeshQuery.QueryAsync(request);
        var captured=await NavMeshQuery.ExportSnapshotAsync().ConfigureAwait(false);
        var result=await online.ConfigureAwait(false);
        Log($"LIVE frame={result.SnapshotFrame} version={captured.Version} status={result.Status} cost={result.Cost} start={request.Start} end={request.End}");
        using var stream=new MemoryStream();
        SnapshotWriter.Write(stream,captured);
        stream.Position=0;
        var clone=SnapshotReader.Read(stream);
        var offline=clone.Query(request);
        Log($"COPY bytes={stream.Length} status={offline.Status} cost={offline.Cost} equal={result.Path.SequenceEqual(offline.Path)}");
        if(!result.Success || !offline.Success || !result.Path.SequenceEqual(offline.Path)) throw new Exception("mismatch");
    }
}
