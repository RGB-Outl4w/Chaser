using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        string RecoveryText(Bag row)
        {
            string key=Session.Failure(row);
            string text=T(key)+Session.DeviceCodes(row);
            int stage=row.Number("StageId",-1);
            if(stage>=0 && stage<Session.Stages.Length)text+="\n"+T("lastStage",T("stage."+Session.Stages[stage]));
            if(key!="rtssFailure" && row.On("FgAttempt") && row.On("RtssLoaded"))
                text+="\n\n"+T("rtssHint");
            if(row.On("FgAttempt"))text+="\n\n"+T("tryNative");
            if(key=="gpuLost" && row.Number("NvHeap")==2)text+="\n"+T("tryHeap");
            if(key=="outOfMemory" || row.Number("Pressure")>0)text+="\n"+T("tryMemory");

            return text;
        }

        // All text copied to the clipboard is derived from allowlisted numbers
        // and fixed identifiers, never the game log, locale or profile strings.
        FrameworkElement DiagnosticActions(Bag row)
        {
            var status=Text(T("reportPrivacy"),14,Muted,false,true);
            var copy=Act(T("copyReport"),()=>{
                try {Clipboard.SetText(Session.Report(row));status.Text=T("reportCopied");}
                catch(System.Runtime.InteropServices.ExternalException){status.Text=T("copyBusy");}
            });
            var more=new Expander{Header=Text(T("details"),15,Ink,true),Foreground=Paint(Ink),
                Content=Box(Text(Details(row),14,Muted,false,true),Field,13).Gap(0,9,4)};
            return V(copy,status.Gap(0,6),more.Gap(0,12));
        }

        void ShowFailure(Bag row,bool current)
        {
            bool native=current && Generation.Requested(draft);
            bool recover=current && !native && File.Exists(store.LastGood);
            string action=native?"reviewNative":recover?"recover":"ok";
            if(!Dialog(T("recovery"),RecoveryText(row),T(action),DiagnosticActions(row),native || recover,true))return;
            if(native)
            {
                var proposal=draft.Copy();
                proposal["Generation"]="off";
                Preview(proposal,T("reviewNative"),T("nativeHint"));
            }
            else if(recover)Recover();
        }
    }
}
