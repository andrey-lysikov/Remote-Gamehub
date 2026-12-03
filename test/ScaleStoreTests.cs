//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using RemoteGameHub.Library;
using RemoteGameHub.Media;
using Xunit;

namespace RemoteGameHub.Tests;

// What a stream changed on a screen and still owes it, kept where a shutdown cannot lose it.
public class ScaleStoreTests
{
    [Fact]
    public void The_first_hdr_switch_remembered_is_the_one_kept_until_it_is_forgotten()
    {
        using var folder = new TestFolder();
        using var database = Database.Open(folder.Path);
        var store = new ScaleStore(database);

        Assert.True(store.RememberHdr(@"\\.\DISPLAY1", true));

        // A later stream finds the screen as the first one left it; that is not the person's own.
        Assert.True(store.RememberHdr(@"\\.\DISPLAY1", false));
        Assert.Equal((@"\\.\DISPLAY1", true), Assert.Single(store.AllHdr()));

        store.ForgetHdr(@"\\.\DISPLAY1");
        Assert.Empty(store.AllHdr());
    }

    [Fact]
    public void A_scale_and_an_hdr_switch_of_one_screen_are_kept_apart()
    {
        using var folder = new TestFolder();
        using var database = Database.Open(folder.Path);
        var store = new ScaleStore(database);

        Assert.Equal(150, store.Remember(@"\\.\DISPLAY1", 150));
        Assert.False(store.RememberHdr(@"\\.\DISPLAY1", false));

        store.Forget(@"\\.\DISPLAY1");
        Assert.Empty(store.All());
        Assert.Single(store.AllHdr());
    }

    [Fact]
    public void The_original_display_mode_survives_reopening_and_later_streams()
    {
        using var folder = new TestFolder();
        var original = new DisplayMode(1920, 1080, 59, 32);

        using (var database = Database.Open(folder.Path))
        {
            var store = new ScaleStore(database);
            Assert.Equal(original, store.RememberMode(@"\\.\DISPLAY1", original, out var created));
            Assert.True(created);
            Assert.Equal(original, store.RememberMode(@"\\.\DISPLAY1", original, out created));
            Assert.False(created);

            // A later stream sees 2880x1800/60, but must not overwrite what the person had.
            Assert.Equal(original, store.RememberMode(@"\\.\DISPLAY1",
                new DisplayMode(2880, 1800, 60, 32)));
        }

        using (var database = Database.Open(folder.Path))
        {
            var store = new ScaleStore(database);
            Assert.Equal((@"\\.\DISPLAY1", original), Assert.Single(store.AllModes()));
            store.ForgetMode(@"\\.\DISPLAY1");
            Assert.Empty(store.AllModes());
        }
    }
}
