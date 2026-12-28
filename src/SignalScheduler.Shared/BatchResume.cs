namespace SignalScheduler.Shared;

// All indexes on the wire are zero based. Source data comes from the frozen batch,
// never from a draft in the editor or the current group selection.
public sealed record ResumePreviewRequest(string JobId,int? Around=null);
public sealed record ResumeLine(int Index,string Identity,string Text,bool Image,string Status)
{
    public string Number=>(Index+1).ToString();
    public string Content=>(Image?"[图片]  ":"")+Text;
}
public sealed record ResumePreview(string JobId,string Revision,string Group,string Script,
    string Reason,int Focus,int Total,bool Direct,bool Confirmed,IReadOnlyList<ResumeLine> Lines);
public sealed record ResumeChoice(string JobId,string Revision,string Decision,int StartIndex,
    bool ConfirmRange=false);
public sealed record ResumeResult(string JobId,string State,int Cursor,string Detail);
