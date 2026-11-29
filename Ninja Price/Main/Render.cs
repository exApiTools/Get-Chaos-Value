using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.Elements.InventoryElements;
using ExileCore.PoEMemory.FilesInMemory;
using ExileCore.Shared.Cache;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;
using ImGuiNET;
using Ninja_Price.Enums;
using Ninja_Price.Settings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text.RegularExpressions;
using static Ninja_Price.Enums.HaggleTypes.HaggleType;
using Color = SharpDX.Color;
using RectangleF = SharpDX.RectangleF;

namespace Ninja_Price.Main;

public partial class Main
{
    public Stopwatch StashUpdateTimer = Stopwatch.StartNew();
    public Stopwatch InventoryUpdateTimer = Stopwatch.StartNew();
    public double StashTabValue { get; set; }
    public double InventoryTabValue { get; set; }
    public List<NormalInventoryItem> ItemList { get; set; } = new List<NormalInventoryItem>();
    public List<CustomItem> FormattedItemList { get; set; } = new List<CustomItem>();

    public List<NormalInventoryItem> InventoryItemList { get; set; } = new List<NormalInventoryItem>();
    public List<CustomItem> FormattedInventoryItemList { get; set; } = new List<CustomItem>();

    public List<CustomItem> ItemsToDrawList { get; set; } = new List<CustomItem>();
    public List<CustomItem> InventoryItemsToDrawList { get; set; } = new List<CustomItem>();
    public StashElement StashPanel { get; set; }
    public InventoryElement InventoryPanel { get; set; }
    public Element HagglePanel { get; set; }

    private CustomItem HoveredItem;
    private RectangleF? HoveredItemTooltipRect;

    private readonly CachedValue<List<ItemOnGround>> _slowGroundItems;
    private readonly CachedValue<List<ItemOnGround>> _groundItems;
    private readonly Dictionary<uint, bool> _soundPlayedTracker = new Dictionary<uint, bool>();

    public Main()
    {
        _slowGroundItems = new TimeCache<List<ItemOnGround>>(GetItemsOnGroundSlow, 500);
        _groundItems = new FrameCache<List<ItemOnGround>>(CacheUtils.RememberLastValue(GetItemsOnGround, new List<ItemOnGround>()));
        _disenchantCache = new TimeCache<List<VillageUniqueDisenchantValue>>(() => GameController.Files.VillageUniqueDisenchantValues.EntriesList, 1000);
    }

    private const float DustBaseMultiplier = 125f; // 100 (3.25 base) x 1.25 (3.26+ scalar)

    private float? ComputeDust(float? baseValue) =>
        baseValue * DustBaseMultiplier * (Math.Clamp(HoveredItem.ItemLevel, 65, 84) - 64) * (1 + HoveredItem.Quality / 50f)
        * (1 + 0.5f * HoveredItem.CorruptionImplicitCount);

    private List<ItemOnGround> GetItemsOnGround(List<ItemOnGround> previousValue)
    {
        var prevDict = previousValue
            .Where(x => x.Type == GroundItemProcessingType.WorldItem)
            .DistinctBy(x => (x.Item.Element?.Address, x.Item.Entity?.Address))
            .ToDictionary(x => (x.Item.Element?.Address, x.Item.Entity?.Address));
        var labelsOnGround = GameController.IngameState.IngameUi.ItemsOnGroundLabelElement.VisibleGroundItemLabels;
        var result = new List<ItemOnGround>();
        foreach (var description in labelsOnGround)
        {
            if (description.Entity.TryGetComponent<WorldItem>(out var worldItem) &&
                worldItem.ItemEntity is { IsValid: true } groundItemEntity)
            {
                var customItem = prevDict.GetValueOrDefault((description.Label?.Address, groundItemEntity.Address))?.Item;
                if (customItem == null)
                {
                    customItem = new CustomItem(groundItemEntity, description.Label);
                    GetValue(customItem);
                }

                result.Add(new ItemOnGround(customItem, GroundItemProcessingType.WorldItem, description.ClientRect));
            }
        }
        result.AddRange(_slowGroundItems.Value);
        foreach (var id in _soundPlayedTracker.Keys.Except(result.Select(x => x.Item.EntityId)).ToList())
        {
            _soundPlayedTracker.Remove(id);
        }
        return result;
    }

    private List<ItemOnGround> GetItemsOnGroundSlow()
    {
        var labelsOnGround = GameController.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
        var result = new List<ItemOnGround>();
        var essencesByName = CollectedData?.Essences?.LinesByName;

        foreach (var labelOnGround in labelsOnGround)
        {
            var item = labelOnGround.ItemOnGround;
            if (item == null) continue;

            if (item.TryGetComponent<HeistRewardDisplay>(out var heistReward) &&
                heistReward.RewardItem is { IsValid: true } heistItemEntity)
            {
                var heistCustomItem = new CustomItem(heistItemEntity, labelOnGround.Label);
                GetValue(heistCustomItem);
                result.Add(new ItemOnGround(heistCustomItem, GroundItemProcessingType.HeistReward, null));
            }
            else if (Settings.GroundItemSettings.PriceEssenceMonoliths &&
                     !Settings.ValuationDisablingSettings.IsValuationDisabled(ItemTypes.Essence) &&
                     essencesByName != null &&
                     item.TryGetComponent<Monolith>(out var monolith) &&
                     !monolith.IsOpened &&
                     labelOnGround.Label is { IsValid: true, IsVisible: true } label)
            {
                Element essencePanel = null;
                var matchedLines = new List<(Element Element, double ChaosValue)>();

                foreach (var childPanel in label.Children)
                {
                    if (!childPanel.IsVisible) continue;
                    foreach (var lineElement in childPanel.Children)
                    {
                        var text = (lineElement.TextNoTags ?? lineElement.Text)?.Trim().Replace('\x2019', '\x27');
                        if (string.IsNullOrEmpty(text)) continue;

                        var essenceSearch = essencesByName.GetValueOrDefault(text);
                        if (essenceSearch != default)
                        {
                            essencePanel ??= childPanel;
                            matchedLines.Add((lineElement, essenceSearch.ChaosEquivalent));
                        }
                    }
                }

                if (matchedLines.Count > 0)
                {
                    var totalChaosValue = matchedLines.Sum(x => x.ChaosValue);
                    var customItem = new CustomItem(item, essencePanel ?? label)
                    {
                        ItemType = ItemTypes.Essence,
                        BaseName = "Essence Monolith",
                        PriceData =
                        {
                            MinChaosValue = totalChaosValue,
                            MaxChaosValue = totalChaosValue,
                        }
                    };
                    result.Add(new ItemOnGround(customItem, GroundItemProcessingType.EssenceMonolith, null, matchedLines));
                }
            }
        }

        return result;
    }

    // TODO: Get hovered items && items from inventory - Getting hovered item  will become useful later on

    public override void Render()
    {
        #region Reset All Data

        StashTabValue = 0;
        InventoryTabValue = 0;
        HoveredItem = null;
        if (_inspectedItem != null)
        {
            GameController.InspectObject(_inspectedItem, "Ninja pricer hovered item");
        }

        StashPanel = (GameController.Game.IngameState.IngameUi.StashElement, GameController.Game.IngameState.IngameUi.GuildStashElement) switch
        {
            ({ IsVisible: false }, { IsVisible: true, IsValid: true } gs) => gs,
            var (s, _) => s
        };
        InventoryPanel = GameController.Game.IngameState.IngameUi.InventoryPanel;
        HagglePanel = GameController.Game.IngameState.IngameUi.HaggleWindow;

        #endregion

        if (CollectedData == null)
        {
            //nothing loaded yet, don't waste time
            return;
        }

        // only update if the time between last update is more than AutoReloadTimer interval
        if (Settings.DataSourceSettings.AutoReload && Settings.DataSourceSettings.LastUpdateTime.AddMinutes(Settings.DataSourceSettings.ReloadPeriod.Value) < DateTime.Now)
        {
            StartDataReload(Settings.DataSourceSettings.EffectiveLeague, true);
            Settings.DataSourceSettings.LastUpdateTime = DateTime.Now;
        }

        if (Settings.DebugSettings.EnableDebugLogging) LogMessage($"{GetCurrentMethod()}.Loop() is Alive", 5, Color.LawnGreen);

        if (Settings.DebugSettings.EnableDebugLogging)
            LogMessage($"{GetCurrentMethod()}: Selected League: {Settings.DataSourceSettings.EffectiveLeague}", 5, Color.White);

        var tabType = StashPanel.VisibleStash?.InvType;

        // Everything is updated, lets check if we should draw
        if (ShouldUpdateValues())
        {
            // Format stash items
            ItemList = StashPanel.IsVisible && tabType != null ? StashPanel.VisibleStash?.VisibleInventoryItems?.ToList() ?? [] : [];
            if (ItemList.Count == 0)
            {
                if (Settings.LeagueSpecificSettings.ShowMercenaryInventoryPrices &&
                    GameController.Game.IngameState.IngameUi.MercenaryEncounterWindow is { IsVisible: true, } mercenaryEncounterWindow)
                {
                    ItemList = mercenaryEncounterWindow.Inventories.SelectMany(x => x.VisibleInventoryItems).ToList();
                }
                if (Settings.LeagueSpecificSettings.ShowRitualWindowPrices &&
                    GameController.Game.IngameState.IngameUi.RitualWindow is { IsVisible: true, Items: { Count: > 0 } ritualItems })
                {
                    ItemList = ritualItems;
                }
                if (Settings.LeagueSpecificSettings.ShowTrappedStashPrices &&
                    GameController.Game.IngameState.IngameUi.TrappedStashWindow is { IsVisible: true, Items: { Count: > 0 } trappedStashItems })
                {
                    ItemList = trappedStashItems;
                }
                else if (Settings.LeagueSpecificSettings.ShowVillageRewardWindowPrices &&
                         GameController.Game.IngameState.IngameUi.VillageRewardWindow is { IsVisible: true, TabContainer.VisibleStash.VisibleInventoryItems: { Count: > 0 } villageItems })
                {
                    ItemList = villageItems.ToList();
                }
                else if (Settings.LeagueSpecificSettings.ShowPurchaseWindowPrices &&
                         GameController.Game.IngameState.IngameUi.PurchaseWindow?.TabContainer?.VisibleStash is { IsVisible: true, VisibleInventoryItems: { Count: > 0 } purchaseWindowItems })
                {
                    ItemList = purchaseWindowItems.ToList();
                }
                else if (Settings.LeagueSpecificSettings.ShowPurchaseWindowPrices &&
                         GameController.Game.IngameState.IngameUi.PurchaseWindowHideout?.TabContainer?.VisibleStash is { IsVisible: true, VisibleInventoryItems: { Count: > 0 } hideoutPurchaseWindowItems })
                {
                    ItemList = hideoutPurchaseWindowItems.ToList();
                }
            }

            FormattedItemList = FormatItems(ItemList);

            if (Settings.DebugSettings.EnableDebugLogging)
                LogMessage($"{GetCurrentMethod()}.Render() Looping if (ShouldUpdateValues())", 5,
                    Color.LawnGreen);

            GetValue(FormattedItemList);
        }

        // Gather all information needed before rendering as we only want to iterate through the list once
        ItemsToDrawList = [];
        foreach (var item in FormattedItemList)
        {
            if (item == null || item.Element.Address == 0) continue; // Item is fucked, skip
            if (!item.Element.IsVisible && item.ItemType != ItemTypes.None)
                continue; // Disregard non visible items as that usually means they aren't part of what we want to look at

            StashTabValue += item.PriceData.MinChaosValue;
            ItemsToDrawList.Add(item);
        }
        if (InventoryPanel.IsVisible)
        {
            if (ShouldUpdateValuesInventory())
            {
                // Format Inventory Items
                InventoryItemList = GetInventoryItems();
                FormattedInventoryItemList = FormatItems(InventoryItemList);

                if (Settings.DebugSettings.EnableDebugLogging)
                    LogMessage($"{GetCurrentMethod()}.Render() Looping if (ShouldUpdateValuesInventory())", 5,
                        Color.LawnGreen);

                GetValue(FormattedInventoryItemList);
            }

            // Gather all information needed before rendering as we only want to iterate through the list once
            InventoryItemsToDrawList = new List<CustomItem>();
            foreach (var item in FormattedInventoryItemList)
            {
                if (item == null || item.Element.Address == 0) continue; // Item is fucked, skip
                if (!item.Element.IsVisible && item.ItemType != ItemTypes.None)
                    continue; // Disregard non visible items as that usually means they aren't part of what we want to look at

                InventoryTabValue += item.PriceData.MinChaosValue;
                InventoryItemsToDrawList.Add(item);
            }
        }

        GetHoveredItem(); // Get information for the hovered item
        DrawGraphics();
    }

    public void DrawGraphics()
    {
        ProcessExpeditionWindow();
        ProcessItemsOnGround();
        ProcessTradeWindow();
        ProcessDivineFontRewards();
        DrawVillageUniqueWindow();
        DrawSkillGemCorruptWindow();
        ShowSanctumOfferPrices();
        ProcessUltimatumPanel();
        ProcessHoveredItem();
        VisibleInventoryValue();
        ProcessExchangeCurrencyPicker();
        ProcessAncestorFightRewards();

        if (StashPanel.IsVisible)
        {
            VisibleStashValue();

            var tabType = StashPanel.VisibleStash?.InvType;
            var layout = Settings.StashValueSettings.GetPriceOverlayLayout(tabType);
            if (!Settings.PriceOverlaySettings.Show ||
                Settings.PriceOverlaySettings.DoNotDrawWhileAnItemIsHovered && HoveredItem != null ||
                !layout.Enabled) return;

            var isDivinationTab = tabType == InventoryType.DivinationStash;
            RectangleF? stashViewport = isDivinationTab
                ? StashPanel.VisibleStash?.GetChildAtIndex(0)?.GetClientRect()
                : null;
            foreach (var customItem in ItemsToDrawList.Where(customItem => customItem.ItemType != ItemTypes.None))
            {
                // Each div card sits in a square cell that's wider than the card, so put its price on
                // the card picture, which is the cell's first child.
                var itemBox = isDivinationTab && customItem.Element.GetChildAtIndex(0) is { IsVisible: true } card
                    ? card.GetClientRect()
                    : (RectangleF?)null;
                PriceBoxOverItem(customItem, stashViewport, null, null, layout, itemBox);
            }
        }
        else if (
            Settings.LeagueSpecificSettings.ShowTrappedStashPrices && GameController.IngameState.IngameUi.TrappedStashWindow.IsVisible ||
            Settings.LeagueSpecificSettings.ShowRitualWindowPrices && GameController.IngameState.IngameUi.RitualWindow.IsVisible ||
            Settings.LeagueSpecificSettings.ShowVillageRewardWindowPrices && GameController.IngameState.IngameUi.VillageRewardWindow.IsVisible ||
            Settings.LeagueSpecificSettings.ShowMercenaryInventoryPrices && GameController.IngameState.IngameUi.MercenaryEncounterWindow.IsVisible ||
            Settings.LeagueSpecificSettings.ShowPurchaseWindowPrices && GameController.IngameState.IngameUi.PurchaseWindow.IsVisible)
        {
            if (!Settings.PriceOverlaySettings.Show || Settings.PriceOverlaySettings.DoNotDrawWhileAnItemIsHovered && HoveredItem != null) return;
            foreach (var customItem in ItemsToDrawList.Where(customItem => customItem.ItemType != ItemTypes.None))
            {
                DrawItemPriceInline(customItem);
            }
        }
    }

    public void ProcessExchangeCurrencyPicker()
    {
        if (GameController.IngameState.IngameUi.CurrencyExchangePanel?.CurrencyPicker is { IsValid: true, IsVisible: true } picker)
        {
            var pickerRect = picker.OptionContainer.GetClientRectCache;
            var anyIntersect = false;
            Element tooltip = null;
            if (GameController.Game.IngameState.UIHover is { Address: not 0, IsValid: true } hover &&
                hover.Tooltip is { IsValid: true, IsVisible: true } foundTooltip)
            {
                tooltip = foundTooltip;
            }

            foreach (var currencyOption in picker.Options)
            {
                var optionRect = currencyOption.GetClientRectCache;
                if (pickerRect.Contains(optionRect.TopLeft))
                {
                    anyIntersect = true;
                    if (currencyOption.ItemType is { } itemType)
                    {
                        var item = new CustomItem(itemType);
                        GetValue(item);
                        var topRight = optionRect.TopRight.ToVector2Num();
                        var bottomRight = optionRect.BottomRight.ToVector2Num();
                        var typePrice = item.PriceData.MinChaosValue;
                        {
                            var text = typePrice.FormatNumber(Settings.VisualPriceSettings.SignificantDigits.Value);
                            var textSize = Graphics.MeasureText(text);
                            var textRect = new RectangleF(topRight.X - textSize.X, topRight.Y, textSize.X, textSize.Y);
                            if ((HoveredItemTooltipRect?.Intersects(textRect) ?? false) ||
                                (tooltip?.GetClientRectCache.Intersects(textRect) ?? false))
                            {
                                continue;
                            }

                            Graphics.DrawTextWithBackground(text, topRight, Settings.VisualPriceSettings.FontColor, FontAlign.Right, Color.Black);
                        }

                        if (currencyOption.Owned is > 0 and var owned)
                        {
                            var totalOwned = typePrice * owned;
                            var text2 = $"Owned: {totalOwned.FormatNumber(Settings.VisualPriceSettings.SignificantDigits.Value)}";
                            var textSize2 = Graphics.MeasureText(text2);
                            var textRect2 = new RectangleF(bottomRight.X - textSize2.X, bottomRight.Y - textSize2.Y, textSize2.X, textSize2.Y);
                            if ((HoveredItemTooltipRect?.Intersects(textRect2) ?? false) ||
                                (tooltip?.GetClientRectCache.Intersects(textRect2) ?? false))
                            {
                                continue;
                            }

                            var ownedOverlayColors = GetOverlayColors(totalOwned);
                            Graphics.DrawTextWithBackground(text2, textRect2.TopLeft.ToVector2Num(), ownedOverlayColors.TextColor, ownedOverlayColors.BackgroundColor);
                        }
                    }
                }
                else if (anyIntersect)
                {
                    break;
                }
            }
        }
    }

    private void DrawItemPriceInline(CustomItem customItem)
    {
        var text = customItem.PriceData.MinChaosValue.FormatNumber(Settings.VisualPriceSettings.SignificantDigits.Value);
        var textSize = Graphics.MeasureText(text);
        var topRight = customItem.Element.GetClientRectCache.TopRight.ToVector2Num();
        if (HoveredItemTooltipRect?.Intersects(new RectangleF(topRight.X - textSize.X, topRight.Y, textSize.X, textSize.Y)) ?? false)
        {
            return;
        }

        var (textColor, backgroundColor) = GetOverlayColors(customItem.PriceData.MinChaosValue);
        var textCenter = new Vector2(topRight.X - textSize.X / 2, topRight.Y);
        Graphics.DrawTextWithBackground(text,
            textCenter,
            textColor, FontAlign.Center, backgroundColor);
    }

    private void ProcessHoveredItem()
    {
        if (!Settings.HoveredItemSettings.Show) return;
        if (HoveredItem == null || HoveredItem.ItemType == ItemTypes.None) return;
        var textSections = new List<string> { "" };
        void AddSection() => textSections.Add("");
        void AddText(string text) => textSections[^1] += text;

        var changeText = $"Change in last 7 Days: {HoveredItem.PriceData.ChangeInLast7Days:+#;-#;0}%";
        var hasMeaningfulSparklinePoints = HoveredItem.PriceData.ChangeSparkline7Days.Any(x => x.HasValue && x.Value != 0f);
        var hasBasePrice = HoveredItem.PriceData.MinChaosValue > 0 || HoveredItem.PriceData.MaxChaosValue > 0;
        var showChangeLine = hasBasePrice && hasMeaningfulSparklinePoints;

        var priceInChaos = HoveredItem.PriceData.MinChaosValue;
        var priceInDivines = priceInChaos / DivinePrice;
        var priceInDivinesText = priceInDivines.FormatNumber(2);
        var minPriceText = priceInChaos.FormatNumber(2, Settings.VisualPriceSettings.MaximalValueForFractionalDisplay);
        AddSection();
        switch (HoveredItem.ItemType)
        {
            case ItemTypes.Currency:
            case ItemTypes.Essence:
            case ItemTypes.Fragment:
            case ItemTypes.Thread:
            case ItemTypes.Scarab:
            case ItemTypes.Resonator:
            case ItemTypes.Fossil:
            case ItemTypes.Oil:
            case ItemTypes.Artifact:
            case ItemTypes.Catalyst:
            case ItemTypes.DeliriumOrbs:
            case ItemTypes.Vials:
            case ItemTypes.DivinationCard:
            case ItemTypes.Incubator:
            case ItemTypes.Wombgift:
            case ItemTypes.Tattoo:
            case ItemTypes.Omen:
            case ItemTypes.KalguuranRune:
            case ItemTypes.AllflameEmber:
            case ItemTypes.DjinnCoin:
            case ItemTypes.Astrolabe:
            case ItemTypes.Ducat:
                if (priceInDivines >= 0.1)
                {
                    var priceInDivinessPerOne = priceInDivines / HoveredItem.CurrencyInfo.StackSize;
                    AddText(priceInDivinessPerOne >= 0.1
                        ? $"\nDivine: {priceInDivinesText}d ({priceInDivinessPerOne.FormatNumber(2)}d per one)"
                        : $"\nDivine: {priceInDivinesText}d");
                }
                AddText($"\nChaos: {minPriceText}c ({(priceInChaos / HoveredItem.CurrencyInfo.StackSize).FormatNumber(2, Settings.VisualPriceSettings.MaximalValueForFractionalDisplay)}c per one)");
                break;
            case ItemTypes.UniqueAccessory:
            case ItemTypes.UniqueArmour:
            case ItemTypes.UniqueFlask:
            case ItemTypes.UniqueJewel:
            case ItemTypes.UniqueMap:
            case ItemTypes.UniqueWeapon:
            case ItemTypes.Viscera:
                if (HoveredItem.UniqueNameCandidates.Any())
                {
                    AddText(HoveredItem.UniqueNameCandidates.Count == 1
                        ? $"\nIdentified as: {HoveredItem.UniqueNameCandidates.First()} (disenchants for {ComputeDust(DisenchantData.Where(y => y.UniqueName == HoveredItem.UniqueNameCandidates.First()).Select(y => (float?)y.Value).FirstOrDefault())})"
                        : $"\nIdentified as one of:\n{string.Join('\n', HoveredItem.UniqueNameCandidates.Select(x => $"{x} (disenchants for {ComputeDust(DisenchantData.Where(y => y.UniqueName == x).Select(y => (float?)y.Value).FirstOrDefault())})"))}");
                }

                AddSection();
                if (priceInDivines >= 0.1)
                {
                    var maxDivinePriceText = (HoveredItem.PriceData.MaxChaosValue / DivinePrice).FormatNumber(2);
                    AddText(priceInDivinesText != maxDivinePriceText 
                        ? $"\nDivine: {priceInDivinesText}d - {maxDivinePriceText}d" 
                        : $"\nDivine: {priceInDivinesText}d");
                }

                var maxPriceText = HoveredItem.PriceData.MaxChaosValue.FormatNumber(2, Settings.VisualPriceSettings.MaximalValueForFractionalDisplay);
                AddText(minPriceText != maxPriceText 
                    ? $"\nChaos: {minPriceText}c - {maxPriceText}c" 
                    : $"\nChaos: {minPriceText}c");

                if (!string.IsNullOrEmpty(HoveredItem.UniqueName))
                {
                    AddText($"\nDisenchants for {ComputeDust(DisenchantData.Where(x => x.UniqueName == HoveredItem.UniqueName).Select(x => (float?)x.Value).FirstOrDefault())}");
                }

                break;
            case ItemTypes.Map:
            case ItemTypes.Invitation:
            case ItemTypes.SkillGem:
            case ItemTypes.ClusterJewel:
            case ItemTypes.InscribedUltimatum:
            case ItemTypes.Beast:
            case ItemTypes.Corpse:
                if (priceInDivines >= 0.1)
                    AddText($"\nDivine: {priceInDivinesText}d");

                AddText($"\nChaos: {minPriceText}c");
                break;
            case ItemTypes.BaseType:
                if (priceInChaos <= 0) break;
                if (priceInDivines >= 0.1)
                    AddText($"\nDivine: {priceInDivinesText}d");

                AddText($"\nChaos: {minPriceText}c");
                AddText("\nBased on BaseType");
                break;
        }

        if (Settings.DebugSettings.EnableDebugLogging)
        {
            AddSection();
            AddText($"\nUniqueName: {HoveredItem.UniqueName}"
                    + $"\nBaseName: {HoveredItem.BaseName}"
                    + $"\nItemType: {HoveredItem.ItemType}"
                    + $"\nMapType: {HoveredItem.MapInfo.MapType}"
                    + $"\nDetailsId: {HoveredItem.PriceData.DetailsId}");
        } 
                
        if (Settings.LeagueSpecificSettings.ShowArtifactChaosPrices)
        {
            if (TryGetArtifactPrice(HoveredItem, out var amount, out var artifactName))
            {
                AddSection();
                AddText($"\nArtifact price: ({(priceInChaos / amount * 100).FormatNumber(2)}c per 100 {artifactName})");
            }
        }

        var nonEmptySections = textSections.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        if (nonEmptySections.Count > 0 || showChangeLine)
        {
            if (Settings.HoveredItemSettings.OffsetX.Value != 0 || Settings.HoveredItemSettings.OffsetY.Value != 0)
            {
                var mousePos = ImGui.GetMousePos();
                mousePos.X += Settings.HoveredItemSettings.OffsetX;
                mousePos.Y += Settings.HoveredItemSettings.OffsetY;
                ImGui.SetNextWindowPos(mousePos);
            }
            
            ImGui.BeginTooltip();
            var hoverTextColor = priceInChaos >= Settings.VisualPriceSettings.ExtraValuableColorThreshold.Value 
                ? Settings.VisualPriceSettings.ExtraValuableColor 
                : priceInChaos >= Settings.VisualPriceSettings.ValuableColorThreshold.Value 
                    ? Settings.VisualPriceSettings.ValuableColor
                    : priceInChaos >= Settings.VisualPriceSettings.SemiValuableColorThreshold.Value 
                        ? Settings.VisualPriceSettings.SemiValuableColor 
                        : null;

            if (hoverTextColor != null)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, hoverTextColor.Value.ToImgui());
            }

            if (showChangeLine)
            {
                ImGui.TextUnformatted(changeText);
                if (Settings.HoveredItemSettings.Sparkline.Enabled)
                {
                    ImGui.SameLine();
                    DrawInlineSparkline(HoveredItem.PriceData.ChangeSparkline7Days, Settings.HoveredItemSettings.Sparkline);
                }

                if (nonEmptySections.Count > 0)
                {
                    ImGui.Separator();
                }
            }

            for (var i = 0; i < nonEmptySections.Count; i++)
            {
                if (i > 0)
                {
                    ImGui.Separator();
                }

                ImGui.TextUnformatted(nonEmptySections[i]);
            }

            if (hoverTextColor != null)
            {
                ImGui.PopStyleColor();
            }

            ImGui.EndTooltip();
        }
    }

    private static void DrawInlineSparkline(List<float?> sparklinePoints, HoveredItemSparklineSettings sparklineSettings)
    {
        var chartWidth = Math.Max(20f, sparklineSettings.Width.Value);
        var chartHeight = Math.Max(8f, sparklineSettings.Height.Value);
        var chartPadding = Math.Max(0f, sparklineSettings.Padding.Value);
        var axisThickness = Math.Max(0.5f, sparklineSettings.BorderThickness.Value);
        var trendThickness = Math.Max(0.5f, sparklineSettings.TrendThickness.Value);

        ImGui.BeginGroup();
        var drawList = ImGui.GetWindowDrawList();
        var chartOrigin = ImGui.GetCursorScreenPos();

        var axisColor = ImGui.GetColorU32(sparklineSettings.AxisColor.Value.ToImgui());
        var upColor = ImGui.GetColorU32(sparklineSettings.UpTrendColor.Value.ToImgui());
        var downColor = ImGui.GetColorU32(sparklineSettings.DownTrendColor.Value.ToImgui());

        var chartMax = chartOrigin + new Vector2(chartWidth, chartHeight);
        drawList.AddRect(chartOrigin, chartMax, axisColor, 0f, axisThickness);

        var innerMin = chartOrigin + new Vector2(chartPadding, chartPadding);
        var innerMax = chartMax - new Vector2(chartPadding, chartPadding);
        var innerSize = new Vector2(Math.Max(1f, innerMax.X - innerMin.X), Math.Max(1f, innerMax.Y - innerMin.Y));

        var numericPoints = sparklinePoints.Where(value => value.HasValue).Select(value => value.Value).ToList();
        if (numericPoints.Count < 2)
        {
            ImGui.Dummy(new Vector2(chartWidth, chartHeight));
            ImGui.EndGroup();
            return;
        }

        var minValue = numericPoints.Min();
        var maxValue = numericPoints.Max();
        var valueRange = Math.Max(maxValue - minValue, 0.001f);

        if (minValue < 0 && maxValue > 0)
        {
            var zeroY = innerMin.Y + innerSize.Y - (0 - minValue) / valueRange * innerSize.Y;
            zeroY = Clamp(zeroY, innerMin.Y, innerMax.Y);
            drawList.AddLine(innerMin with {Y = zeroY}, innerMax with {Y = zeroY}, axisColor, axisThickness);
        }

        Vector2? previousScreenPoint = null;
        for (var i = 0; i < sparklinePoints.Count; i++)
        {
            var pointValue = sparklinePoints[i];
            if (!pointValue.HasValue)
            {
                previousScreenPoint = null;
                continue;
            }

            var xRatio = sparklinePoints.Count == 1 ? 0 : i / (float)(sparklinePoints.Count - 1);
            var screenX = Clamp(innerMin.X + xRatio * innerSize.X, innerMin.X, innerMax.X);
            var screenY = Clamp(innerMin.Y + innerSize.Y - (pointValue.Value - minValue) / valueRange * innerSize.Y, innerMin.Y, innerMax.Y);
            var currentScreenPoint = new Vector2(screenX, screenY);
            if (previousScreenPoint.HasValue)
            {
                drawList.AddLine(previousScreenPoint.Value, currentScreenPoint, pointValue.Value >= 0 ? upColor : downColor, trendThickness);
            }

            previousScreenPoint = currentScreenPoint;
        }

        ImGui.Dummy(new Vector2(chartWidth, chartHeight));
        ImGui.EndGroup();
        return;

        static float Clamp(float value, float min, float max)
        {
            return Math.Max(min, Math.Min(max, value));
        }
    }

    private void VisibleStashValue()
    {
        try
        {
            if (!Settings.StashValueSettings.Show ||
                !StashPanel.IsVisible ||
                !Settings.StashValueSettings.IgnoreChatPanel && GameController.Game.IngameState.IngameUi.ChatTitlePanel.IsVisible) return;
            {
                var pos = new Vector2(Settings.StashValueSettings.PositionX.Value, Settings.StashValueSettings.PositionY.Value);
                var chaosValue = StashTabValue;
                var topValueItems = GetTopValueItems(ItemsToDrawList)
                    .Take(Settings.StashValueSettings.TopValuedItemCount.Value)
                    .ToList();

                DrawWorthWidget(chaosValue, pos, Settings.VisualPriceSettings.SignificantDigits.Value, Settings.VisualPriceSettings.FontColor, Settings.StashValueSettings.EnableBackground,
                    topValueItems);
            }
        }
        catch (Exception e)
        {
            // ignored
            if (Settings.DebugSettings.EnableDebugLogging)
            {
                LogMessage("Error in: VisibleStashValue, restart PoEHUD.", 5, Color.Red);
                LogMessage(e.ToString(), 5, Color.Orange);
            }
        }
    }

    private static IEnumerable<CustomItem> GetTopValueItems(List<CustomItem> items)
    {
        return items
            .Where(x => x.PriceData.MinChaosValue != 0)
            .GroupBy(x => (x.PriceData.DetailsId, x.BaseName, 
                UniqueName: x.ItemType == ItemTypes.Beast ? null : x.UniqueName, 
                x.ItemType, x.CapturedMonsterName))
            .Select(group => new CustomItem
            {
                PriceData = { MinChaosValue = group.Sum(i => i.PriceData.MinChaosValue) },
                CurrencyInfo = { StackSize = group.Sum(i => i.CurrencyInfo.StackSize) },
                BaseName = group.Key.ItemType switch
                {
                    ItemTypes.Beast => group.Key.CapturedMonsterName,
                    _ => string.IsNullOrWhiteSpace(group.Key.UniqueName) ? group.Key.BaseName : group.Key.UniqueName,
                },
            })
            .OrderByDescending(x => x.PriceData.MinChaosValue);
    }

    private void DrawWorthWidget(double chaosValue, Vector2 pos, int significantDigits, Color textColor, bool drawBackground, List<CustomItem> topValueItems) => DrawWorthWidget("", false, chaosValue, pos, significantDigits, textColor, drawBackground, topValueItems);
    private void DrawWorthWidget(string initialString, bool indent, double chaosValue, Vector2 pos, int significantDigits, Color textColor, bool drawBackground, List<CustomItem> topValueItems)
    {
        var text = $"{initialString}{(indent ? "\t" : "")}Chaos: {chaosValue.FormatNumber(significantDigits)}\n" +
                   $"{(indent ? "\t" : "")}Divine: {(chaosValue / DivinePrice).FormatNumber(significantDigits)}";
        if (topValueItems.Count > 0)
        {
            var maxChaosValueLength = topValueItems.Max(x => x.PriceData.MinChaosValue.FormatNumber(2, forceDecimals: true).Length);
            var topValuedTexts = string.Join("\n",
                topValueItems.Select(x => $"{x.PriceData.MinChaosValue.FormatNumber(2, forceDecimals: true).PadLeft(maxChaosValueLength)}: {x}" +
                                          (x.CurrencyInfo.StackSize > 0 ? $" ({x.CurrencyInfo.StackSize})" : null)));
            text += $"\nTop value:\n{topValuedTexts}";
        }

        var box = Graphics.DrawText(text, pos, textColor);
        if (drawBackground)
        {
            Graphics.DrawBox(pos, pos + new Vector2(box.X, box.Y), Color.Black);
        }
    }

    private void VisibleInventoryValue()
    {
        try
        {
            var inventory = GameController.Game.IngameState.IngameUi.InventoryPanel;
            if (!Settings.InventoryValueSettings.Show.Value || !inventory.IsVisible) return;
            {
                var pos = new Vector2(Settings.InventoryValueSettings.PositionX.Value, Settings.InventoryValueSettings.PositionY.Value);
                DrawWorthWidget(InventoryTabValue, pos, Settings.VisualPriceSettings.SignificantDigits.Value, Settings.VisualPriceSettings.FontColor, false, []);
            }
        }
        catch (Exception e)
        {
            // ignored
            if (Settings.DebugSettings.EnableDebugLogging)
            {

                LogMessage("Error in: VisibleInventoryValue, restart PoEHUD.", 5, Color.Red);
                LogMessage(e.ToString(), 5, Color.Orange);
            }
        }
    }

    private (Color TextColor, Color BackgroundColor) GetOverlayColors(double chaosValue)
    {
        if (chaosValue >= Settings.VisualPriceSettings.ExtraValuableColorThreshold.Value)
        {
            return (Settings.VisualPriceSettings.ExtraValuableColor, Settings.VisualPriceSettings.ExtraValuableBackgroundColor);
        }

        if (chaosValue >= Settings.VisualPriceSettings.ValuableColorThreshold.Value)
        {
            return (Settings.VisualPriceSettings.ValuableColor, Settings.VisualPriceSettings.BackgroundColor);
        }

        if (chaosValue >= Settings.VisualPriceSettings.SemiValuableColorThreshold.Value)
        {
            return (Settings.VisualPriceSettings.SemiValuableColor, Settings.VisualPriceSettings.BackgroundColor);
        }

        return (Settings.VisualPriceSettings.FontColor, Settings.VisualPriceSettings.BackgroundColor);
    }

    private void PriceBoxOverItem(CustomItem item, RectangleF? containerBox, Color? textColor = null, Color? backgroundColor = null, StashPriceOverlayLayout layout = null, RectangleF? itemBox = null)
    {
        var itemValue = item.PriceData.MinChaosValue;

        if (Settings.PriceOverlaySettings.ShowAboveMinValueOnly && Settings.PriceOverlaySettings.MinValueForDisplay >= itemValue) return;

        layout ??= new StashPriceOverlayLayout();

        var box = itemBox ?? item.Element.GetClientRect();
        var h = Math.Abs(Settings.PriceOverlaySettings.BoxHeight.Value);

        const float gap = 2f;
        var barTopY = (layout.Vertical, layout.Edge) switch
        {
            (PriceOverlayVertical.Top, PriceOverlayEdge.Outside) => box.Top - gap - h,
            (PriceOverlayVertical.Top, PriceOverlayEdge.Inside) => box.Top + gap,
            (PriceOverlayVertical.Bottom, PriceOverlayEdge.Outside) => box.Bottom + gap,
            (PriceOverlayVertical.Bottom, PriceOverlayEdge.Inside) => box.Bottom - gap - h,
            _ => throw new ArgumentOutOfRangeException(nameof(layout), $"{layout.Vertical}, {layout.Edge}", "Unexpected price overlay layout.")
        };

        var drawBox = new RectangleF(box.X, barTopY, box.Width, h);

        (containerBox ?? default).Contains(ref drawBox, out var contains);
        if (containerBox != null && !contains || (HoveredItemTooltipRect?.Intersects(drawBox) ?? false)) return;
        var overlayColors = GetOverlayColors(item.PriceData.MinChaosValue);
        Graphics.DrawBox(drawBox, backgroundColor ?? overlayColors.BackgroundColor);
        var textPosition = new Vector2(drawBox.Center.X, drawBox.Center.Y - ImGui.GetTextLineHeight() / 2);

        if (Settings.PriceOverlaySettings.ShowUnitValue)
        {
            itemValue /= item.CurrencyInfo.StackSize;
            if (itemValue < Settings.PriceOverlaySettings.UnitValueHintThreshold) textColor = Color.Red;
        }

        Graphics.DrawText(itemValue.FormatNumber(Settings.VisualPriceSettings.SignificantDigits.Value), textPosition, textColor ?? overlayColors.TextColor, FontAlign.Center);
    }

    private void PriceBoxOverItemHaggle(CustomItem item)
    {
        var box = item.Element.GetClientRect();
        var drawBox = new RectangleF(box.X, box.Y + 2, box.Width, +Settings.PriceOverlaySettings.BoxHeight);
        var position = new Vector2(drawBox.Center.X, drawBox.Center.Y - ImGui.GetTextLineHeight() / 2);

        if (item.PriceData.ItemBasePrices.Count == 0)
            return;

        Graphics.DrawBox(drawBox, Settings.VisualPriceSettings.BackgroundColor);
        Graphics.DrawText(item.PriceData.ItemBasePrices.Max().FormatNumber(Settings.VisualPriceSettings.SignificantDigits.Value), position, Settings.VisualPriceSettings.FontColor, FontAlign.Center);
        if (Settings.DebugSettings.EnableDebugLogging)
            Graphics.DrawText(string.Join(",", item.PriceData.ItemBasePrices), position, Settings.VisualPriceSettings.FontColor, FontAlign.Center);
    }

    private void ProcessExpeditionWindow()
    {
        if (!Settings.LeagueSpecificSettings.ShowExpeditionVendorOverlay || !HagglePanel.IsVisible) return;

        // Return Haggle Window Type
        var haggleText = HagglePanel.GetChildFromIndices(6, 2, 0)?.Text;

        var haggleType = haggleText switch
        {
            "Exchange" => Exchange,
            "Gamble" => Gamble,
            "Deal" => Deal,
            "Haggle" => Haggle,
            _ => None
        };

        var inventory = HagglePanel.GetChildFromIndices(8, 1, 0, 0);
        var itemList = inventory?.GetChildrenAs<NormalInventoryItem>().Skip(1).ToList() ?? [];
        if (haggleType == Gamble)
        {
            if (Settings.DebugSettings.EnableDebugLogging)
            {
                foreach (var (item, index) in itemList.Select((item, index) => (item, index)))
                {
                    LogMessage(
                        $"Haggle Item[{index}]: {GameController.Files.BaseItemTypes.Translate(item.Item.Path).BaseName}");
                }
            }

            var formattedItemList = FormatItems(itemList);

            foreach (var customItem in formattedItemList)
            {
                GetValueHaggle(customItem);
                try
                {
                    PriceBoxOverItemHaggle(customItem);
                }
                catch (Exception e)
                {
                    // ignored
                    if (Settings.DebugSettings.EnableDebugLogging)
                    {
                        LogMessage("Error in: ExpeditionGamble, restart PoEHUD.", 5, Color.Red);
                        LogMessage(e.ToString(), 5, Color.Orange);
                    }
                }
            }
        }

        if (haggleType == Haggle)
        {
            var formattedItemList = GetValue(FormatItems(itemList));
            var tooltipRect = HoveredItem?.Element.AsObject<HoverItemIcon>()?.Tooltip?.GetClientRect() ?? new RectangleF(0, 0, 0, 0);
            foreach (var customItem in formattedItemList)
            {
                var box = customItem.Element.GetClientRectCache;
                if (tooltipRect.Intersects(box))
                {
                    continue;
                }

                if (customItem.PriceData.MinChaosValue > 0)
                {
                    Graphics.DrawText(customItem.PriceData.MinChaosValue.FormatNumber(2), box.TopRight.ToVector2Num(), Settings.VisualPriceSettings.FontColor, FontAlign.Right);
                }

                if (Settings.LeagueSpecificSettings.ShowArtifactChaosPrices && TryGetArtifactPrice(customItem, out var amount, out var artifactName))
                {
                    var text = $"[{artifactName[..3]}]\n" +
                               (customItem.PriceData.MinChaosValue > 0
                                   ? (customItem.PriceData.MinChaosValue / amount * 100).FormatNumber(2)
                                   : "");
                    var textSize = Graphics.MeasureText(text);
                    var leftTop = box.BottomLeft.ToVector2Num() - new Vector2(0, textSize.Y);
                    Graphics.DrawTextWithBackground(text, leftTop, Settings.VisualPriceSettings.FontColor, Color.Black);
                }
            }
        }
    }

    private void ProcessTradeWindow()
    {
        if (!Settings.TradeWindowSettings.Show) return;

        var (yourItems, theirItems, element) =
            (GameController.IngameState.IngameUi.TradeWindow,
             GameController.IngameState.IngameUi.SellWindow,
             GameController.IngameState.IngameUi.SellWindowHideout)
                switch
                {
                    ({ IsVisible: true } trade, _, _) => (trade.YourOffer, trade.OtherOffer, trade.SellDialog),
                    (_, { IsVisible: true } sell, _) => (sell.YourOfferItems, sell.OtherOfferItems, sell.SellDialog),
                    (_, _, { IsVisible: true } sellHideout) => (sellHideout.YourOfferItems, sellHideout.OtherOfferItems, sellHideout.SellDialog),
                    (_, _, _) => (null, null, null),
                };
        if (yourItems == null || theirItems == null || element == null || yourItems.Count + theirItems.Count == 0)
        {
            return;
        }

        var yourFormattedItems = GetValue(FormatItems(yourItems));
        var theirFormatterItems = GetValue(FormatItems(theirItems));
        var yourTradeWindowValue = yourFormattedItems.Sum(x => x.PriceData.MinChaosValue);
        var theirTradeWindowValue = theirFormatterItems.Sum(x => x.PriceData.MinChaosValue);
        var textPosition = new Vector2(element.GetClientRectCache.Right, element.GetClientRectCache.Center.Y - ImGui.GetTextLineHeight() * 3) 
                         + new Vector2(Settings.TradeWindowSettings.OffsetX, Settings.TradeWindowSettings.OffsetY);
        DrawWorthWidget("Theirs\n", true, theirTradeWindowValue, textPosition, 2, Settings.VisualPriceSettings.FontColor, true, []);
        textPosition.Y += ImGui.GetTextLineHeight() * 3;
        var diff = theirTradeWindowValue - yourTradeWindowValue;
        DrawWorthWidget("Profit/Loss\n", true, diff, textPosition, 2, diff switch { > 0 => Color.Green, 0 => Settings.VisualPriceSettings.FontColor, < 0 => Color.Red, double.NaN => Color.Purple }, true, []);
        textPosition.Y += ImGui.GetTextLineHeight() * 3;
        DrawWorthWidget("Yours\n", true, yourTradeWindowValue, textPosition, 2, Settings.VisualPriceSettings.FontColor, true, []);
    }

    private void ProcessDivineFontRewards()
    {
        if ((!Settings.PriceOverlaySettings.DoNotDrawWhileAnItemIsHovered || HoveredItem == null) &&
            GameController.IngameState.IngameUi.LabyrinthDivineFontPanel is { IsVisible: true, GemElements: { Count: > 0 } options })
        {
            foreach (var x in options.Where(x => x.IsVisible))
            {
                try
                {
                    var customItem = new CustomItem(x[0].Entity, x);
                    GetValue(customItem);
                    PriceBoxOverItem(customItem, null, Color.White);
                }
                catch (Exception ex)
                {
                    LogError(ex.ToString());
                }
            }
        }
    }

    private string _disenchantFilter = "";
    private float _minDisenchantValue = 0;
    private float _maxDisenchantCost = 1000;
    private readonly CachedValue<List<VillageUniqueDisenchantValue>> _disenchantCache;
    private static List<(string UniqueName, float Value)> _persistedDisenchantData;
    private static List<VillageUniqueDisenchantValue> _lastLiveData;

    private List<(string UniqueName, float Value)> DisenchantData
    {
        get
        {
            var live = _disenchantCache.Value;
            if (live?.Count > 0 && live != _lastLiveData)
            {
                _lastLiveData = live;
                _persistedDisenchantData = live
                    .Select(x => (x.UniqueName?.Text?.Replace('\x2019', '\x27') ?? "", x.Value))
                    .ToList();
            }
            return _persistedDisenchantData ?? [];
        }
    }

    private void DrawVillageUniqueWindow()
    {
        if (Settings.LeagueSpecificSettings.ShowVillageUniqueDisenchantValueWindow)
        {
            var show = true;
            if (ImGui.Begin("Unique disenchant values", ref show))
            {
                ImGui.SliderFloat("Minimum disenchant value", ref _minDisenchantValue, 0, 1000000);
                ImGui.SliderFloat("Maximum disenchant cost", ref _maxDisenchantCost, 0, 100000);
                ImGui.InputTextWithHint("##filter", "Filter", ref _disenchantFilter, 200);
                if (ImGui.BeginTable("Unique disenchant values", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.Sortable | ImGuiTableFlags.SizingFixedFit))
                {
                    ImGui.TableSetupColumn("Name (click to search on trade)");
                    ImGui.TableSetupColumn("Price");
                    ImGui.TableSetupColumn("Dust");
                    ImGui.TableSetupColumn("Dust/chaos", ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending);
                    ImGui.TableHeadersRow();
                    var uniquePrices = CollectedData.UniqueArmours.Lines.GroupBy(x => x.Name).ToDictionary(x => x.Key, x => x.Min(y => y.ChaosValue ?? 0))
                        .Concat(CollectedData.UniqueWeapons.Lines.GroupBy(x => x.Name).ToDictionary(x => x.Key, x => x.Min(y => y.ChaosValue ?? 0)))
                        .Concat(CollectedData.UniqueAccessories.Lines.GroupBy(x => x.Name).ToDictionary(x => x.Key, x => x.Min(y => y.ChaosValue ?? 0)))
                        .ToDictionary(x => x.Key.Replace('\x2019', '\x27'), x => x.Value);
                    var excludedUniques = CollectedData.UniqueFlasks.Lines.Select(x => x.Name)
                        .Concat(CollectedData.UniqueMaps.Lines.Select(x => x.Name))
                        .Concat(CollectedData.UniqueJewels.Lines.Select(x => x.Name))
                        .Select(x => x.Replace('\x2019', '\x27'))
                        .ToHashSet();

                    var unfilteredItems = DisenchantData.ExceptBy(excludedUniques, x => x.UniqueName)
                        .Select(x => (
                            Name: x.UniqueName,
                            Cost: uniquePrices.GetValueOrDefault(x.UniqueName),
                            Value: x.Value * 2500,
                            ValuePerChaos: uniquePrices.TryGetValue(x.UniqueName, out var price) ? x.Value * 2500 / Math.Max(1, price) : 0))
                        .ToList();
                    var items = unfilteredItems.Any()
                        ? unfilteredItems
                            .Where(x => string.IsNullOrEmpty(_disenchantFilter) || x.Name.Contains(_disenchantFilter, StringComparison.InvariantCultureIgnoreCase))
                            .Where(x => x.Value >= _minDisenchantValue)
                            .Where(x => x.Cost <= _maxDisenchantCost)
                            .ToList()
                        : [("No items in game's memory...\nYou may need to approach Rog and give him\na unique one for data to show up", 0, -1, 0)];
                    var sortSpecs = ImGui.TableGetSortSpecs();
                    if (sortSpecs.SpecsCount > 0)
                    {
                        object SortSelector((string Name, double Cost, float Value, double ValuePerChaos) x) =>
                            sortSpecs.Specs.ColumnIndex switch
                            {
                                0 => x.Name,
                                1 => x.Cost,
                                2 => x.Value,
                                3 => x.ValuePerChaos,
                                _ => 0,
                            };

                        if (sortSpecs.Specs.SortDirection == ImGuiSortDirection.Ascending)
                        {
                            items = items.OrderBy(SortSelector).ToList();
                        }
                        else if (sortSpecs.Specs.SortDirection == ImGuiSortDirection.Descending)
                        {
                            items = items.OrderByDescending(SortSelector).ToList();
                        }
                    }

                    foreach (var item in items)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        if (item.Value == -1)
                        {
                            ImGui.TextUnformatted(item.Name);
                        }
                        else if (ImGui.Selectable(item.Name))
                        {
                            var query = $$$"""{"query":{"status":{"option":"online"},"term":"{{{item.Name}}}","stats":[{"type":"and","filters":[]}]},"sort":{"price":"asc"}}""";
                            Process.Start(new ProcessStartInfo(
                                $"https://www.pathofexile.com/trade/search/{Settings.DataSourceSettings.EffectiveLeague}?q={WebUtility.UrlEncode(query)}")
                            {
                                UseShellExecute = true
                            });
                        }

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{item.Cost:0.##}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{item.Value:F0}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{item.ValuePerChaos:F0}");
                    }

                    ImGui.EndTable();
                }

                ImGui.End();
            }

            Settings.LeagueSpecificSettings.ShowVillageUniqueDisenchantValueWindow.Value = show;
        }
    }

    private string _gemFilter = "";
    private float _minGemDivinePrice = 0.5f;
    private int _minGemListings = 10;

    private void DrawSkillGemCorruptWindow()
    {
        if (Settings.LeagueSpecificSettings.ShowSkillGemCorruptWindow)
        {
            var show = true;
            if (ImGui.Begin("Skill Gem Corruption Prices", ref show))
            {
                ImGui.SliderFloat("Minimum corrupted sale value", ref _minGemDivinePrice, 0, 100);
                ImGui.SliderInt("Minimum corrupted listings", ref _minGemListings, 0, 100);
                ImGui.InputTextWithHint("##filter", "Filter", ref _gemFilter, 200);
                if (ImGui.BeginTable("Skill Gem Corruption Prices", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.Sortable | ImGuiTableFlags.SizingFixedFit))
                {
                    ImGui.TableSetupColumn("Name");
                    ImGui.TableSetupColumn("Price (uncorrupted)");
                    ImGui.TableSetupColumn("Price (corrupted)");
                    ImGui.TableSetupColumn("Price (corrupted failed)");
                    ImGui.TableSetupColumn("Profit Ratio", ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending);
                    ImGui.TableSetupColumn("Listings");
                    ImGui.TableHeadersRow();

                    // uncorrupted = highest level gem with no corruption and 20 quality
                    // corrupted = highest level gem with corruption and 23 quality
                    // corrupted failed = same gem level and quality as uncorrupted, but with corruption
                    var gemGroups = (CollectedData.SkillGems.Lines ?? [])
                        .Where(x => string.IsNullOrEmpty(_gemFilter) || x.Name.Contains(_gemFilter, StringComparison.InvariantCultureIgnoreCase))
                        .GroupBy(x => x.Name)
                        .Where(x => x.Any(y => y.Corrupted && (y.DivineValue ?? 0) >= _minGemDivinePrice))
                        .ToDictionary(x => x.Key, x => x.ToList());
                    var gems = gemGroups.Select(gemGroup =>
                        {
                            var uncorruptedGem = gemGroup.Value
                                .Where(x => !x.Corrupted)
                                .OrderByDescending(x => x.GemLevel)
                                .ThenByDescending(x => x.GemQuality)
                                .FirstOrDefault();
                            var corruptedGem = gemGroup.Value
                                .Where(x => x.Corrupted)
                                .OrderByDescending(x => x.GemLevel)
                                .ThenByDescending(x => x.GemQuality)
                                .FirstOrDefault();
                            var corruptedFailedGem = gemGroup.Value
                                .Where(x => x.Corrupted)
                                .FirstOrDefault(x => x.GemLevel == uncorruptedGem?.GemLevel && x.GemQuality == uncorruptedGem?.GemQuality);
                            var uncorruptedPrice = uncorruptedGem?.DivineValue ?? 0;
                            var corruptedPrice = corruptedGem?.DivineValue ?? 0;
                            return (
                                Name: gemGroup.Key,
                                UncorruptedPrice: uncorruptedPrice,
                                CorruptedPrice: corruptedPrice,
                                CorruptedFailedPrice: corruptedFailedGem?.DivineValue ?? 0,
                                Listings: corruptedGem?.ListingCount ?? 0,
                                Ratio: uncorruptedPrice > 0 ? corruptedPrice / uncorruptedPrice : 0.0);
                        })
                        .Where(x => x.Listings >= _minGemListings)
                        .ToList();
                    var sortSpecs = ImGui.TableGetSortSpecs();
                    if (sortSpecs.SpecsCount > 0)
                    {
                        object SortSelector((string Name, double UncorruptedPrice, double CorruptedPrice, double CorruptedFailedPrice, int Listings, double Ratio) x) =>
                            sortSpecs.Specs.ColumnIndex switch
                            {
                                0 => x.Name,
                                1 => x.UncorruptedPrice,
                                2 => x.CorruptedPrice,
                                3 => x.CorruptedFailedPrice,
                                4 => x.Ratio,
                                5 => x.Listings,
                                _ => 0,
                            };

                        if (sortSpecs.Specs.SortDirection == ImGuiSortDirection.Ascending)
                        {
                            gems = gems.OrderBy(SortSelector).ToList();
                        }
                        else if (sortSpecs.Specs.SortDirection == ImGuiSortDirection.Descending)
                        {
                            gems = gems.OrderByDescending(SortSelector).ToList();
                        }
                    }

                    foreach (var gem in gems)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(gem.Name);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{gem.UncorruptedPrice:0.##}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{gem.CorruptedPrice:0.##}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{gem.CorruptedFailedPrice:0.##}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{gem.Ratio:0.##}");
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{gem.Listings}");
                    }

                    ImGui.EndTable();
                }

                ImGui.End();
            }

            Settings.LeagueSpecificSettings.ShowSkillGemCorruptWindow.Value = show;
        }
    }

    private static readonly Regex SanctumOfferParse = new(
        @"(Receive)\s((?'currencysize'(\d+))x(?'currencyname'.*))\s(right now|at the end of the next Floor|at the end of the Floor|on completing the Sanctum)$",
        RegexOptions.Compiled);

    private void ShowSanctumOfferPrices()
    {
        if (!Settings.LeagueSpecificSettings.ShowSanctumRewardPrices ||
            GameController.IngameState.IngameUi.SanctumRewardWindow is not
            {
                IsVisible: true,
                RewardElements: { Count: > 0 } rewardElements
            })
            return;

        foreach (var offer in rewardElements)
        {
            var offerText = offer.Children[1].Text;
            if (offerText == null) continue;
            var match = SanctumOfferParse.Match(offerText);
            if (!match.Success)
            {
                continue;
            }

            var currencyName = match.Groups["currencyname"].Value.Trim().Replace("Orbs", "Orb").TrimEnd('s');
            var stackSizeText = match.Groups["currencysize"].ValueSpan.Trim();
            if (!int.TryParse(stackSizeText, out var stackSize))
                continue;
            var data = new CustomItem
            {
                CurrencyInfo = new CustomItem.CurrencyData
                {
                    IsShard = false,
                    StackSize = stackSize
                },
                BaseName = currencyName,
                ItemType = ItemTypes.Currency,
                Element = offer.GetChildFromIndices(0, 0),
            };
            GetValue(data);
            PriceBoxOverItem(data, null);
        }
    }

    private void ProcessAncestorFightRewards()
    {
        if ((!Settings.PriceOverlaySettings.DoNotDrawWhileAnItemIsHovered || HoveredItem == null) &&
            GameController.IngameState.IngameUi.AncestorFightSelectionWindow is { IsVisible: true, Options: { Count: > 0 } options } window)
        {
            var containerBounds = window.TableContainer.GetClientRectCache;
            foreach (var x in options)
            {
                try
                {
                    var customItem = new CustomItem(x.Reward, x.RewardElement);
                    GetValue(customItem);
                    PriceBoxOverItem(customItem, containerBounds);
                }
                catch (Exception ex)
                {
                    LogError(ex.ToString());
                }
            }
        }
    }

    private void ProcessItemsOnGround()
    {
        if (!Settings.GroundItemSettings.PriceItemsOnGround && !Settings.UniqueIdentificationSettings.ShowRealUniqueNameOnGround && !Settings.GroundItemSettings.PriceHeistRewards) return;
        if (GameController.IngameState.IngameUi.FullscreenPanels.Any(x => x.IsVisible)) return;
        //this window allows us to change the size of the text we draw to the background list
        //yeah, it's weird
        ImGui.Begin("lmao",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
        // finally so a throw while drawing can't skip End() - that left imgui asserting Missing End() on "lmao"
        try
        {
            DrawGroundItems();
        }
        finally
        {
            ImGui.End();
        }
    }

    private void DrawGroundItems()
    {
        var drawList = ImGui.GetBackgroundDrawList();
        var tooltipRect = HoveredItem?.Element.AsObject<HoverItemIcon>()?.Tooltip?.GetClientRect() ?? new RectangleF(0, 0, 0, 0);
        var leftPanelRect = GameController.IngameState.IngameUi.OpenLeftPanel.Address != 0
                                ? GameController.IngameState.IngameUi.OpenLeftPanel.GetClientRectCache
                                : RectangleF.Empty;
        var rightPanelRect = GameController.IngameState.IngameUi.OpenRightPanel.Address != 0
                                 ? GameController.IngameState.IngameUi.OpenRightPanel.GetClientRectCache
                                 : RectangleF.Empty;
        foreach (var (item, processingType, clientRect, essenceLines) in _groundItems.Value)
        {
            var box = clientRect ?? item.Element.GetClientRect();
            switch (processingType)
            {
                case GroundItemProcessingType.WorldItem:
                {
                    if (Settings.SoundNotificationSettings.Enabled && 
                        !_soundPlayedTracker.ContainsKey(item.EntityId))
                    {
                        var matchingCustomFile =
                            item.UniqueNameCandidates.Any() ||
                            !string.IsNullOrEmpty(item.UniqueName)
                                ? item.UniqueNameCandidates
                                    .DefaultIfEmpty(item.UniqueName)
                                    .Select(x => _soundFiles.GetValueOrDefault(x))
                                    .FirstOrDefault(x => x != null)
                                : null;
                        if (item.PriceData.MaxChaosValue >= Settings.SoundNotificationSettings.ValueThreshold ||
                            Settings.SoundNotificationSettings.PlayCustomSoundsIfBelowThreshold && matchingCustomFile != null)
                        {
                            if (_soundPlayedTracker.TryAdd(item.EntityId, true))
                            {
                                var defaultFile = Path.Join(ConfigDirectory, "default.wav");
                                if (matchingCustomFile != null && !File.Exists(matchingCustomFile))
                                {
                                    LogError($"Unable to find {matchingCustomFile}. It was probably deleted. Reload the sound list to update your preferences");
                                    matchingCustomFile = null;
                                }

                                var fileToPlay = matchingCustomFile ?? defaultFile;

                                if (File.Exists(fileToPlay))
                                {
                                    GameController.SoundController.PlaySound(fileToPlay, Settings.SoundNotificationSettings.Volume);
                                }
                                else if (fileToPlay == defaultFile)
                                {
                                    LogError(
                                        $"Unable to find the default sound file ({defaultFile}) to play. Disable the sound notification feature, reload the sound list to let the plugin create it, or create it yourself");
                                }
                            }
                        }
                    }

                    if (!tooltipRect.Intersects(box) && !leftPanelRect.Intersects(box) && !rightPanelRect.Intersects(box))
                    {
                        var isValuable = item.PriceData.MaxChaosValue >= Settings.VisualPriceSettings.ValuableColorThreshold.Value;

                        if (Settings.GroundItemSettings.PriceItemsOnGround &&
                            (Settings.GroundItemSettings.OnlyPriceItemsAboveThreshold
                                ? item.PriceData.MinChaosValue >= Settings.GroundItemSettings.ValueThreshold
                                : item.PriceData.MinChaosValue > 0) &&
                            (!Settings.GroundItemSettings.OnlyPriceUniquesOnGround || item.Rarity == ItemRarity.Unique))
                        {
                            var s = item.PriceData.MinChaosValue.FormatNumber(2);
                            if (item.PriceData.MaxChaosValue > item.PriceData.MinChaosValue)
                                s += $"-{item.PriceData.MaxChaosValue.FormatNumber(2)}";

                            using (Graphics.SetTextScale(Settings.GroundItemSettings.GroundPriceTextScale))
                            {
                                var textSize = Graphics.MeasureText(s);
                                var textPos = new Vector2(box.Right - textSize.X, box.Top);
                                Graphics.DrawBox(textPos, new Vector2(box.Right, box.Top + textSize.Y), Settings.GroundItemSettings.GroundPriceBackgroundColor);
                                Graphics.DrawText(s, textPos, isValuable ? Settings.VisualPriceSettings.ValuableColor : Settings.VisualPriceSettings.FontColor);
                            }
                        }

                        if (Settings.UniqueIdentificationSettings.ShowRealUniqueNameOnGround && !item.IsIdentified && item.Rarity == ItemRarity.Unique)
                        {
                            float GetRatio(string text)
                            {
                                var textSize = Graphics.MeasureText(text);
                                return Math.Min(box.Width * Settings.UniqueIdentificationSettings.UniqueLabelSize / textSize.X, (box.Height - 2) / textSize.Y);
                            }

                            void DrawOnItemLabel(float scale, string text, Color backgroundColor, Color textColor)
                            {
                                // A label whose rect reads empty or as garbage (zero height while the game changes it) gives a
                                // negative or non-finite scale, and ImGui aborts the whole HUD on a negative font size.
                                if (!(scale > 0) || !float.IsFinite(scale))
                                {
                                    return;
                                }

                                ImGui.PushFont(null, ImGui.GetStyle().FontSizeBase * scale);
                                var newTextSize = ImGui.CalcTextSize(text);
                                var textPosition = box.Center.ToVector2Num() - newTextSize / 2;
                                var (backgroundLeft, backgroundRight) = Settings.UniqueIdentificationSettings.BackgroundCoversWholeLabel
                                    ? (box.Left + 1, box.Right - 1)
                                    : (textPosition.X, textPosition.X + newTextSize.X);
                                drawList.AddRectFilled(new Vector2(backgroundLeft, box.Top + 1), new Vector2(backgroundRight, box.Bottom - 1), backgroundColor.ToImgui());
                                drawList.AddText(textPosition, textColor.ToImgui(), text);
                                ImGui.PopFont();
                            }

                            if (item.UniqueNameCandidates.Any())
                            {
                                if (Settings.UniqueIdentificationSettings.OnlyShowRealUniqueNameForValuableUniques && !isValuable)
                                {
                                    continue;
                                }

                                var textColor = isValuable ? Settings.UniqueIdentificationSettings.ValuableUniqueItemNameTextColor : Settings.UniqueIdentificationSettings.UniqueItemNameTextColor;
                                var backgroundColor = isValuable
                                    ? Settings.UniqueIdentificationSettings.ValuableUniqueItemNameBackgroundColor
                                    : Settings.UniqueIdentificationSettings.UniqueItemNameBackgroundColor;
                                var (text, ratio) = Enumerable.Range(1, item.UniqueNameCandidates.Count).Select(perOneLine =>
                                        string.Join('\n', MoreLinq.Extensions.BatchExtension.Batch(item.UniqueNameCandidates, perOneLine)
                                            .Select(onLine => string.Join(" / ", onLine))))
                                    .Select(text => (text, ratio: GetRatio(text)))
                                    .MaxBy(x => x.ratio);

                                DrawOnItemLabel(ratio, text, backgroundColor, textColor);
                            }
                            else if (Settings.UniqueIdentificationSettings.ShowWarningTextForUnknownUniques)
                            {
                                const string text = "???";
                                var ratio = GetRatio(text);
                                DrawOnItemLabel(ratio, text, Color.Blue, Color.Red);
                            }
                        }
                    }
                    break;
                }
                case GroundItemProcessingType.HeistReward:
                {
                    if (Settings.GroundItemSettings.PriceHeistRewards && !leftPanelRect.Contains(box.TopRight) && !rightPanelRect.Contains(box.TopRight))
                    {
                        if (item.PriceData.MinChaosValue > 0)
                        {
                            var s = item.PriceData.MinChaosValue.FormatNumber(2);
                            if (item.PriceData.MaxChaosValue > item.PriceData.MinChaosValue)
                            {
                                s += $"-{item.PriceData.MaxChaosValue.FormatNumber(2)}";
                            }

                            using (Graphics.SetTextScale(Settings.GroundItemSettings.GroundPriceTextScale))
                            {
                                var textSize = Graphics.MeasureText(s);
                                var textPos = new Vector2(box.Right - textSize.X, box.Top);
                                Graphics.DrawBox(textPos, textPos + textSize, Settings.GroundItemSettings.GroundPriceBackgroundColor);
                                Graphics.DrawText(s, textPos, Settings.VisualPriceSettings.FontColor);
                            }
                        }
                    }

                    break;
                }
                case GroundItemProcessingType.EssenceMonolith:
                {
                    var passesThreshold = Settings.GroundItemSettings.OnlyPriceItemsAboveThreshold
                        ? item.PriceData.MinChaosValue >= Settings.GroundItemSettings.ValueThreshold
                        : item.PriceData.MinChaosValue > 0;

                    if (Settings.GroundItemSettings.PriceEssenceMonoliths &&
                        passesThreshold &&
                        item.Element is { IsValid: true, IsVisible: true } &&
                        !tooltipRect.Intersects(box) &&
                        !leftPanelRect.Intersects(box) &&
                        !rightPanelRect.Intersects(box))
                    {
                        var isValuable = item.PriceData.MaxChaosValue >= Settings.VisualPriceSettings.ValuableColorThreshold.Value;
                        var totalText = $"Total: {item.PriceData.MinChaosValue.FormatNumber(2)}";
                        using (Graphics.SetTextScale(Settings.GroundItemSettings.GroundPriceTextScale))
                        {
                            var textSize = Graphics.MeasureText(totalText);
                            var textPos = new Vector2(box.Right - textSize.X, box.Top);
                            Graphics.DrawBox(textPos, textPos + textSize, Settings.GroundItemSettings.GroundPriceBackgroundColor);
                            Graphics.DrawText(totalText, textPos, isValuable ? Settings.VisualPriceSettings.ValuableColor : Settings.VisualPriceSettings.FontColor);
                        }

                        if (Settings.GroundItemSettings.ShowIndividualEssencePrices && essenceLines != null)
                        {
                            using (Graphics.SetTextScale(Settings.GroundItemSettings.GroundPriceTextScale))
                            {
                                foreach (var (lineElement, chaosValue) in essenceLines)
                                {
                                    var linePassesThreshold = Settings.GroundItemSettings.OnlyPriceItemsAboveThreshold
                                        ? chaosValue >= Settings.GroundItemSettings.ValueThreshold
                                        : chaosValue > 0;
                                    if (!linePassesThreshold || lineElement is not { IsValid: true, IsVisible: true }) continue;
                                    var lineRect = lineElement.GetClientRect();
                                    if (lineRect.Height <= 0) continue;

                                    var isLineValuable = chaosValue >= Settings.VisualPriceSettings.ValuableColorThreshold.Value;
                                    var lineText = chaosValue.FormatNumber(2);
                                    var lineTextSize = Graphics.MeasureText(lineText);
                                    var linePos = new Vector2(box.Right - lineTextSize.X, lineRect.Top);
                                    Graphics.DrawBox(linePos, linePos + lineTextSize, Settings.GroundItemSettings.GroundPriceBackgroundColor);
                                    Graphics.DrawText(lineText, linePos, isLineValuable ? Settings.VisualPriceSettings.ValuableColor : Settings.VisualPriceSettings.FontColor);
                                }
                            }
                        }
                    }

                    break;
                }
            }
                
        }
    }

    private void ProcessUltimatumPanel()
    {
        var ultimatumPanel = GameController.IngameState.IngameUi.UltimatumPanel;
        if (!Settings.LeagueSpecificSettings.ShowUltimatumOverlay || ultimatumPanel is not
            {
                IsVisible: true
            })
            return;

        var earnedRewardsInventory = ultimatumPanel.EarnedRewardsInventory;
        var earnedItems = earnedRewardsInventory?.VisibleInventoryItems ?? [];
        var earnedItemsFormatted = GetValue(FormatItems(earnedItems));

        if (earnedRewardsInventory is { IsVisible: true })
        {
            foreach (var customItem in earnedItemsFormatted)
            {
                if (customItem.PriceData.MinChaosValue > 0)
                    DrawItemPriceInline(customItem);
            }
        }
        else
        {
            var itemList = ultimatumPanel.NextRewardInventory?.VisibleInventoryItems ?? [];

            var formattedItemList = GetValue(FormatItems(itemList));

            foreach (var customItem in formattedItemList)
            {
                if (customItem.PriceData.MinChaosValue > 0)
                    DrawItemPriceInline(customItem);
            }

            itemList = ultimatumPanel.LastRewardInventory?.VisibleInventoryItems ?? [];

            formattedItemList = GetValue(FormatItems(itemList));

            foreach (var customItem in formattedItemList)
            {
                if (customItem.PriceData.MinChaosValue > 0)
                    DrawItemPriceInline(customItem);
            }

            var initialString = "(cached)\n";
            if (GameController.IngameState.ServerData.NPCInventories.FirstOrDefault(x => x.Inventory.InventType == InventoryTypeE.UltimatumEarnedRewards)?.Inventory is { } inventory)
            {
                var items = inventory.Items.Select(x => new CustomItem(x, null)).ToList();
                GetValue(items);
                earnedItemsFormatted = items;
                initialString = "";
            }

            DrawWorthWidget(initialString, false,
                earnedItemsFormatted.Sum(x => x.PriceData.MinChaosValue),
                ultimatumPanel.OpenEarnedRewardsInventoryButton.GetClientRectCache.TopRight.ToVector2Num(),
                2, Color.White, true,
                GetTopValueItems(earnedItemsFormatted).Take(10).ToList());
        }
    }

    private bool TryGetArtifactPrice(CustomItem item, out double amount, out string artifactName)
    {
        amount = 0;
        artifactName = null;
        if (item?.Element == null)
            return false;

        Element GetElementByString(Element element, string str, int maxDepth)
        {
            if (element == null || string.IsNullOrWhiteSpace(str) || !element.IsValid)
                return null;

            if (element.Text?.Trim() == str)
                return element;

            if (maxDepth <= 0)
                return null;

            return element.Children.Select(c => GetElementByString(c, str, maxDepth - 1)).FirstOrDefault(e => e != null);
        }

        var costElement = GetElementByString(item.Element?.AsObject<HoverItemIcon>()?.Tooltip, "Cost:", 15);
        if (costElement?.Parent == null || 
            costElement.Parent.ChildCount < 2 ||
            costElement.Parent.GetChildAtIndex(1).ChildCount < 3)
            return false;
        var amountText = costElement.Parent.GetChildFromIndices(1, 0)?.Text;
        if (amountText == null)
            return false;
        artifactName = costElement.Parent.GetChildFromIndices(1, 2)?.Text;
        if (artifactName == null)
            return false;
        if (costElement.Text.Equals("Cost:")) // Tujen haggling
        {
            if (!int.TryParse(amountText.TrimEnd('x').Replace(".", null), NumberStyles.Integer, CultureInfo.InvariantCulture, out var amountInt))
            {
                return false;
            }

            amount = amountInt;
            return true;
        }

        if (costElement.Text.Equals("Cost Per Unit:")) // Artifact stacks (Dannig)
        {
            if (!double.TryParse(amountText, NumberStyles.Float, CultureInfo.InvariantCulture, out var costPerUnit))
            {
                return false;
            }

            amount = item.CurrencyInfo.StackSize * costPerUnit;
            return true;
        }

        return false;
    }
}

internal record ItemOnGround(CustomItem Item, GroundItemProcessingType Type, RectangleF? ClientRect, IReadOnlyList<(Element Element, double ChaosValue)> EssenceLines = null);