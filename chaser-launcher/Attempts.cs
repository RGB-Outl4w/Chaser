using System;
using System.Linq;

namespace Chaser
{
    // Bounded to this window and installation. Closing the launcher drops the
    // summary. Persistent history continues to contain gameplay metrics only.
    internal sealed class Attempts
    {
        internal enum Operation { Play, Prepare, Driver }
        internal enum Result { Cancelled, Succeeded, Failed }
        internal sealed class Entry
        {
            public Operation Kind;
            public Result State;
            public int Warnings;
            public string Error;
        }
        internal Entry Last,LastFailure;
        public void Clear(){Last=null;LastFailure=null;}
        static readonly string[] Problems={
            "badShaders","badGame","badRuntime","staleRuntime","diskLow","lowRam","writeFail","ioFail",
            "nvFailed","buildFailed","sourceMismatch","missingSidecar","invalidProfile","settingsChanged",
            "sdkMissing","setupDisk","bindFailed","timeout","missingGame","badSource","downloadFailed"
        };
        public void Record(Operation kind,Result state,string key="",int warnings=0)
        {
            bool known=Problems.Contains(key) || (key!="" && Session.Failures.Contains(key));
            Last=new Entry{Kind=kind,State=state,Warnings=Math.Max(0,warnings),
                Error=state==Result.Failed?(known?key:"operationFailed"):""};
            if(state==Result.Failed)LastFailure=Last;
        }
        public string Describe(Entry item,Func<string,string> label)
        {
            string operation=label(item.Kind==Operation.Prepare?"prepareAuto":item.Kind==Operation.Driver?"nvTitle":"play");
            string status=item.State==Result.Failed?label(item.Error):label(item.State==Result.Succeeded?"attemptOk":"attemptCancel");
            return operation+" · "+status+(item.Warnings==0?"":"\n"+label("attemptWarnings")+" "+item.Warnings);
        }
    }

    internal sealed partial class Shell
    {
        readonly Attempts attempts=new Attempts();
        void Remember(Attempts.Operation kind,Attempts.Result result,string key="",int warnings=0)
        {
            if(store.Global.Get("History","1")=="1")attempts.Record(kind,result,key,warnings);
        }
    }
}
