using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class UiItemPanelClassifierTests
{
    [Fact]
    public void Classify_RecognizesNpcVendorWindow_OnLeftHalfWithPurchaseOrTradeTexts()
    {
        var kind = UiItemPanelClassifier.Classify(
            ["Zarka", "Purchase Items", "Gold: 1,240"],
            gridX: 80f, gridY: 180f, gridW: 420f, gridH: 480f, slotCount: 24,
            winW: 1920f, winH: 1080f);

        Assert.Equal(UiItemPanelKind.Npc, kind);
    }

    [Fact]
    public void Classify_RecognizesStashWindow_WhenStashOrGuildStashTextPresent()
    {
        var stash = UiItemPanelClassifier.Classify(
            ["Stash", "Tab 1", "Affinity"],
            gridX: 40f, gridY: 150f, gridW: 520f, gridH: 520f, slotCount: 60,
            winW: 1920f, winH: 1080f);
        var guildStash = UiItemPanelClassifier.Classify(
            ["Guild Stash", "Withdraw"],
            gridX: 40f, gridY: 150f, gridW: 520f, gridH: 520f, slotCount: 40,
            winW: 1920f, winH: 1080f);

        Assert.Equal(UiItemPanelKind.Stash, stash);
        Assert.Equal(UiItemPanelKind.Stash, guildStash);
    }

    [Fact]
    public void Classify_RejectsRitualShop_PlayerRightInventory_AndFlaskRow()
    {
        // Ritual shop window must never be mistaken for an NPC vendor or Stash.
        Assert.Equal(UiItemPanelKind.Unknown, UiItemPanelClassifier.Classify(
            ["Rituals Remaining: 2", "Tribute: 1,590"],
            gridX: 120f, gridY: 200f, gridW: 400f, gridH: 360f, slotCount: 12,
            winW: 1920f, winH: 1080f));

        // Player backpack / equipment sits on the right half of the screen.
        Assert.Equal(UiItemPanelKind.Unknown, UiItemPanelClassifier.Classify(
            ["Purchase Items", "Inventory"],
            gridX: 1180f, gridY: 420f, gridW: 540f, gridH: 260f, slotCount: 20,
            winW: 1920f, winH: 1080f));

        // Flask bar sits at bottom-left as a small horizontal row.
        Assert.Equal(UiItemPanelKind.Unknown, UiItemPanelClassifier.Classify(
            ["Purchase Items"],
            gridX: 60f, gridY: 960f, gridW: 220f, gridH: 70f, slotCount: 2,
            winW: 1920f, winH: 1080f));
    }

    [Fact]
    public void Classify_RejectsGridLabeledOnlyAsInventoryOrCharacter()
    {
        Assert.Equal(UiItemPanelKind.Unknown, UiItemPanelClassifier.Classify(
            ["Inventory", "Gold"],
            gridX: 400f, gridY: 300f, gridW: 300f, gridH: 300f, slotCount: 12,
            winW: 1920f, winH: 1080f));
    }

    [Fact]
    public void Classify_AllowsSparseStashOrNpcTabInUpperArea()
    {
        var sparseStash = UiItemPanelClassifier.Classify(
            ["Stash", "Tab 1"],
            gridX: 60f, gridY: 180f, gridW: 120f, gridH: 80f, slotCount: 1,
            winW: 1920f, winH: 1080f);

        Assert.Equal(UiItemPanelKind.Stash, sparseStash);

        var sparseNpc = UiItemPanelClassifier.Classify(
            ["Rewards", "Purchase"],
            gridX: 90f, gridY: 210f, gridW: 160f, gridH: 90f, slotCount: 2,
            winW: 1920f, winH: 1080f);

        Assert.Equal(UiItemPanelKind.Npc, sparseNpc);
    }
}
