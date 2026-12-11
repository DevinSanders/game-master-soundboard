using CommunityToolkit.Mvvm.Messaging.Messages;

namespace SoundBoard.UI.Messages;

/// <summary>
/// Sent when a <see cref="SoundBoard.Core.Models.Track"/> is saved in the
/// Track Editor so open views (Library, Shortcuts, Popped Shortcut Pages,
/// Presets, Playlists) can refresh their cached track rows without forcing
/// a full soundboard page reset.
/// </summary>
public sealed class TrackUpdatedMessage : ValueChangedMessage<int>
{
    /// <param name="trackId">Id of the track that was updated.</param>
    public TrackUpdatedMessage(int trackId) : base(trackId) { }
}
