namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>What a transport that outlives its clients tells the task registry (spec 006, 0.8.0).</summary>
public interface IServerTasks
{
    /// <summary>A session ended: nobody can reach its tasks any more, so those still running are cancelled.</summary>
    void EndSession(string session);

    /// <summary>
    /// The server is stopping: the open listens end and the running tasks are cancelled, so that no open request holds the
    /// process for the whole of its shutdown timeout.
    /// </summary>
    void EndAll();
}
