using Avalonia.Headless.XUnit;
using Microsoft.EntityFrameworkCore;
using SoundBoard.Core.Audio;
using SoundBoard.Core.Models;
using SoundBoard.Core.Services;
using SoundBoard.Tests.Fakes;
using SoundBoard.UI.Services;
using SoundBoard.UI.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace SoundBoard.Tests.UI;

/// <summary>
/// End-to-end tests for track persistence -> <see cref="SoundBoard.UI.Messages.TrackUpdatedMessage"/>
/// propagation to shortcuts/popouts, live playback updates on <see cref="PlayingTrackViewModel"/>,
/// and opening the Track/Preset editor directly from a shortcut button.
/// </summary>
public class TrackUpdateAndShortcutSyncTests
{
    [AvaloniaFact]
    public void TrackEditor_EditStartEndAndFades_PersistsAndUpdatesShortcutsWithoutResettingPage()
    {
        using var fixture = new SqliteInMemoryDbFixture();

        int trackId;
        int page1Id;
        int page2Id;
        using (var db = fixture.CreateContext())
        {
            var track = new Track { Name = "Tavern Ambience", FilePath = "missing.wav" };
            db.Tracks.Add(track);
            var p1 = new ShortcutPage { Name = "Page 1", OrderIndex = 0 };
            var p2 = new ShortcutPage { Name = "Page 2", OrderIndex = 1 };
            db.ShortcutPages.AddRange(p1, p2);
            db.SaveChanges();

            trackId = track.Id;
            page1Id = p1.Id;
            page2Id = p2.Id;

            db.ShortcutButtons.Add(new ShortcutButton
            {
                ShortcutPageId = page2Id,
                TrackId = trackId,
                Label = "Tavern Ambience",
                Row = 0
            });
            db.SaveChanges();
        }

        var engine = Substitute.For<IAudioPlaybackEngine>();
        engine.ActiveItems.Returns(new ObservableCollection<IActiveMixerItem>());
        var windowManager = Substitute.For<IWindowManagerService>();
        var samplerChain = Substitute.For<ISamplerChainService>();
        var samplerLauncher = Substitute.For<ISamplerLauncherService>();
        var pluginService = Substitute.For<IPluginService>();
        var lockService = new SoundboardLockService();

        using var shortcutsVm = new ShortcutsViewModel(
            fixture.Factory,
            engine,
            windowManager,
            samplerChain,
            samplerLauncher,
            pluginService,
            lockService,
            () => new TrackEditorViewModel(fixture.Factory, engine, pluginService),
            () => new PresetEditorViewModel(fixture.Factory, engine, samplerChain, pluginService, windowManager, samplerLauncher));

        // Select Page 2 and open a popout for Page 2.
        shortcutsVm.SelectedPage = shortcutsVm.VisiblePages.First(p => p.Id == page2Id);
        var page2Model = shortcutsVm.SelectedPage!;
        using var poppedVm = new PoppedShortcutPageViewModel(fixture.Factory, engine, lockService, page2Model);

        // Open TrackEditor for the track and mutate StartPoint, EndPoint, FadeIn, FadeOut.
        Track loadedTrack;
        using (var db = fixture.CreateContext())
            loadedTrack = db.Tracks.AsNoTracking().First(t => t.Id == trackId);

        using var editorVm = new TrackEditorViewModel(fixture.Factory, engine, pluginService);
        editorVm.Track = loadedTrack;
        // TotalDurationSeconds defaults to 300 when FilePath doesn't exist.
        editorVm.TotalDurationSeconds.Should().Be(300);

        editorVm.StartPointSeconds = 12.5;
        editorVm.EndPointSeconds = 45.0;
        editorVm.FadeInSeconds = 2.5;
        editorVm.FadeOutSeconds = 3.5;
        editorVm.Persistence.Flush();

        // DB should have all 4 fields persisted.
        using (var db = fixture.CreateContext())
        {
            var saved = db.Tracks.AsNoTracking().First(t => t.Id == trackId);
            saved.StartPoint.Should().Be(TimeSpan.FromSeconds(12.5));
            saved.EndPoint.Should().Be(TimeSpan.FromSeconds(45.0));
            saved.FadeInDuration.Should().Be(TimeSpan.FromSeconds(2.5));
            saved.FadeOutDuration.Should().Be(TimeSpan.FromSeconds(3.5));
        }

        // ShortcutsViewModel should still be on Page 2 and hold refreshed Track data.
        shortcutsVm.SelectedPage.Should().NotBeNull();
        shortcutsVm.SelectedPage!.Id.Should().Be(page2Id);
        var btnTrack = shortcutsVm.CurrentButtons.Single().ButtonModel.Track!;
        btnTrack.StartPoint.Should().Be(TimeSpan.FromSeconds(12.5));
        btnTrack.EndPoint.Should().Be(TimeSpan.FromSeconds(45.0));
        btnTrack.FadeInDuration.Should().Be(TimeSpan.FromSeconds(2.5));
        btnTrack.FadeOutDuration.Should().Be(TimeSpan.FromSeconds(3.5));

        // PoppedShortcutPageViewModel should also have refreshed Track data.
        var poppedTrack = poppedVm.CurrentButtons.Single().ButtonModel.Track!;
        poppedTrack.StartPoint.Should().Be(TimeSpan.FromSeconds(12.5));
        poppedTrack.EndPoint.Should().Be(TimeSpan.FromSeconds(45.0));
    }

    [AvaloniaFact]
    public void ShortcutsViewModel_OpenTargetEditorFor_OpensTrackAndPresetEditorsWithFreshDbState()
    {
        using var fixture = new SqliteInMemoryDbFixture();

        int trackId;
        int presetId;
        using (var db = fixture.CreateContext())
        {
            var track = new Track { Name = "Sword Clash", FilePath = "sword.wav", StartPoint = TimeSpan.FromSeconds(1) };
            var preset = new Preset { Name = "Combat Scene" };
            db.Tracks.Add(track);
            db.Presets.Add(preset);
            db.SaveChanges();
            trackId = track.Id;
            presetId = preset.Id;

            var page = new ShortcutPage { Name = "Main", OrderIndex = 0 };
            db.ShortcutPages.Add(page);
            db.SaveChanges();

            db.ShortcutButtons.AddRange(
                new ShortcutButton { ShortcutPageId = page.Id, TrackId = trackId, Label = "Sword", Row = 0 },
                new ShortcutButton { ShortcutPageId = page.Id, PresetId = presetId, Label = "Combat", Row = 1 });
            db.SaveChanges();
        }

        var engine = Substitute.For<IAudioPlaybackEngine>();
        engine.ActiveItems.Returns(new ObservableCollection<IActiveMixerItem>());
        var windowManager = Substitute.For<IWindowManagerService>();
        var samplerChain = Substitute.For<ISamplerChainService>();
        var samplerLauncher = Substitute.For<ISamplerLauncherService>();
        var pluginService = Substitute.For<IPluginService>();
        var lockService = new SoundboardLockService();

        using var shortcutsVm = new ShortcutsViewModel(
            fixture.Factory,
            engine,
            windowManager,
            samplerChain,
            samplerLauncher,
            pluginService,
            lockService,
            () => new TrackEditorViewModel(fixture.Factory, engine, pluginService),
            () => new PresetEditorViewModel(fixture.Factory, engine, samplerChain, pluginService, windowManager, samplerLauncher));

        // Mutate StartPoint in DB behind the shortcut button's back to prove OpenTargetEditorFor loads fresh DB state.
        fixture.Factory.EditorSave<Track>(trackId, t => t.StartPoint = TimeSpan.FromSeconds(4.5));

        var trackBtn = shortcutsVm.CurrentButtons.First(b => b.IsTrackTarget);
        var presetBtn = shortcutsVm.CurrentButtons.First(b => b.IsPresetTarget);

        shortcutsVm.OpenTargetEditorFor(trackBtn);
        windowManager.Received(1).ShowWindow(
            Arg.Is<TrackEditorViewModel>(vm => vm.Track != null && vm.Track.Id == trackId && vm.Track.StartPoint == TimeSpan.FromSeconds(4.5)),
            $"track-editor-{trackId}",
            Arg.Any<string>(),
            900,
            820);

        shortcutsVm.OpenTargetEditorFor(presetBtn);
        windowManager.Received(1).ShowWindow(
            Arg.Is<PresetEditorViewModel>(vm => vm.Preset != null && vm.Preset.Id == presetId),
            $"preset-editor-{presetId}",
            Arg.Any<string>(),
            1100,
            700);
    }

    [Fact]
    public void PlayingTrackViewModel_FadeOutAndLiveSettings_PropagateToProvider()
    {
        var src = new FakeSeekableSampleProvider(sampleRate: 1000, channels: 1, duration: TimeSpan.FromSeconds(10));
        var provider = new TrackSampleProvider(src);
        var track = new Track
        {
            Id = 1,
            Name = "Test",
            FadeOutDuration = TimeSpan.FromSeconds(1)
        };

        var vm = new PlayingTrackViewModel(track, provider);
        provider.FadeOutDuration.Should().Be(TimeSpan.FromSeconds(1));

        vm.FadeOutDuration = TimeSpan.FromSeconds(2.5);
        provider.FadeOutDuration.Should().Be(TimeSpan.FromSeconds(2.5));

        vm.ApplyLiveSettings(
            fadeOut: TimeSpan.FromSeconds(3),
            startPoint: TimeSpan.FromSeconds(2),
            updateStartPoint: true,
            endPoint: TimeSpan.FromSeconds(8),
            updateEndPoint: true);

        provider.FadeOutDuration.Should().Be(TimeSpan.FromSeconds(3));
        provider.StartPoint.Should().Be(TimeSpan.FromSeconds(2));
        provider.EndPoint.Should().Be(TimeSpan.FromSeconds(8));
        vm.EffectiveDurationSeconds.Should().BeApproximately(6.0, 0.01);
    }
}
