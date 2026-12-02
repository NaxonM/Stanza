using System;
using System.Collections.Generic;
using Stanza.Models;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class UIThreadPerformanceTests
{
    [Fact]
    public void LyricsService_PropertyChangedOrder_RaisesSyncedAndPlainBeforeState()
    {
        var service = LyricsService.Instance;
        var order = new List<string>();

        void Handler(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(LyricsService.SyncedLyrics)
                or nameof(LyricsService.PlainLyrics)
                or nameof(LyricsService.State))
            {
                order.Add(e.PropertyName);
            }
        }

        service.PropertyChanged += Handler;
        try
        {
            service.Reset();

            int stateIdx = order.LastIndexOf(nameof(LyricsService.State));
            int syncedIdx = order.LastIndexOf(nameof(LyricsService.SyncedLyrics));
            int plainIdx = order.LastIndexOf(nameof(LyricsService.PlainLyrics));

            Assert.True(syncedIdx >= 0, "SyncedLyrics should have been raised");
            Assert.True(plainIdx >= 0, "PlainLyrics should have been raised");
            Assert.True(stateIdx >= 0, "State should have been raised");

            Assert.True(syncedIdx < stateIdx, $"SyncedLyrics ({syncedIdx}) must precede State ({stateIdx})");
            Assert.True(plainIdx < stateIdx, $"PlainLyrics ({plainIdx}) must precede State ({stateIdx})");
        }
        finally
        {
            service.PropertyChanged -= Handler;
        }
    }
}
