using Sekiban.Dcb.Tags;
namespace Dcb.ImmutableModels.States.ClassRoom;

/// <summary>
///     A classroom that exists. The type is closed: the compiler knows every state, so a switch that forgets one does
///     not build. Before the classroom is created, the state is EmptyTagStatePayload.
/// </summary>
public closed record ClassRoomState : ITagStatePayload;
