namespace Farol.Tools.Infrastructure.Tasks;

/// <summary>
/// The protocol a task was created in. A task answers only to requests of its own form (spec 004): the other form's
/// <c>tasks/get</c> finds no such task.
/// </summary>
internal enum TaskForm
{
    /// <summary>Tasks of specification 2025-11-25 (spec 003): the client asks with <c>task</c> on the call.</summary>
    Classic,

    /// <summary>The 2026-07-28 extension <c>io.modelcontextprotocol/tasks</c> (spec 004): the server decides.</summary>
    Extension,
}
