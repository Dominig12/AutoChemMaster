namespace AutoChemMaster.Chemistry;
public static class FermiObservation
{
    // Game publishes rounded volumes and pH, not the processing flag or purity.
    // Accept skipped frames from network/coalesced UI updates, never a regression.
    public static int Match(PlanStep step,Inventory observed,decimal? ph,int prior)
    {
        if(step.Fermi is not {} f||ph is null)return -1;
        if(!SynthesisPlanner.Matches(new(step.After.Dose,observed.Beaker,step.After.Storage),observed))return -1;
        for(int i=f.Frames.Length-1;i>=Math.Max(0,prior);i--)
        {
            var frame=f.Frames[i];
            if(Math.Abs(frame.PH-ph.Value)>0.05m)continue;
            if(SynthesisPlanner.Matches(new(step.After.Dose,frame.Contents,step.After.Storage),observed))return i;
        }
        return -1;
    }
}
