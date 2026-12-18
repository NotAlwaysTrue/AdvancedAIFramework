using Barotrauma;
using Barotrauma.Plugins;
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]
public sealed class Report : IBarotraumaPlugin
{
    float time;
    public void Init(){File.AppendAllText("trial.log","REPORT INIT\n");}
    public void Dispose(){}
    public void OnContentLoaded(){
        File.AppendAllText("trial.log","REPORT CONTENT\n");
        GameMain.waitForKeyHit=false;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
    }
    void Tick(float dt){
        time+=dt;
        if(time>2){
            time=0;
            File.WriteAllLines("diag.log", DebugConsole.Messages.Select(x=>x.Text));
        }
    }
}
