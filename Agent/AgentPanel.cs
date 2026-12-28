using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using ReLogic.OS;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI.Elements;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.UI.Chat;

namespace TerraBlind;

public partial class NativeAgent
{
    internal static CodexAgent ChatContext(Player player) => _instance?.Session(player)?._codex;
}

public sealed partial class AgentPanel : ModSystem
{
    sealed record Bot(int Id, string Name, int Owner);
    sealed record Message(int Bot, bool Sent, string Text);
    static readonly List<Bot> bots = new();
    static readonly List<Message> messages = new();
    static readonly Dictionary<int, string> statuses = new();
    static int messageVersion;
    static bool unread;
    static ulong refreshAt;
    static string notice = "";
    bool inventoryWasOpen;

    UserInterface ui;
    PanelState state;
    internal static Player ChatRecipient => ModContent.GetInstance<AgentPanel>()?.state?.SelectedBot ?? NativeAgent.DefaultHostedTarget;
    internal static Player OpenRecipient => ModContent.GetInstance<AgentPanel>()?.state is { Open: true } panel ? panel.SelectedBot : null;
    Vector2 viewport;
    int blockedFrames;
    bool reportedMovement;

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || Main.gameMenu || !Main.hasFocus || HostedBot.Piloting) return;
        var player = Main.LocalPlayer;
        var triggers = PlayerInput.Triggers.Current;
        bool mapped = triggers.Left || triggers.Right || triggers.Jump;
        bool applied = player.controlLeft || player.controlRight || player.controlJump;
        if (mapped && applied)
        {
            if (!reportedMovement || blockedFrames >= 15) DiagLog.Write("[player-input] movement reached player");
            reportedMovement = true;
            blockedFrames = 0;
            return;
        }
        if (Main.drawingPlayerChat || Main.editSign || Main.editChest ||
            !mapped && !Held("Left") && !Held("Right") && !Held("Jump"))
        {
            blockedFrames = 0;
            return;
        }
        if (++blockedFrames == 15)
            DiagLog.Write($"[player-input] mapped={mapped} applied={applied} blocked={Main.blockInput} writing={PlayerInput.WritingText} owner={Main.CurrentInputTextTakerOverride?.GetType().FullName ?? "none"} panel={state?.Open} inventory={Main.playerInventory}");

        static bool Held(string action)
        {
            if (!PlayerInput.CurrentProfile.InputModes[InputMode.Keyboard].KeyStatus.TryGetValue(action, out var bindings)) return false;
            foreach (var binding in bindings)
                if (Enum.TryParse<Keys>(binding, out var key) && Main.keyState.IsKeyDown(key)) return true;
            return false;
        }
    }

    static bool Multiplayer => Main.netMode == NetmodeID.MultiplayerClient;
    static string T(string en, string zh) => Language.ActiveCulture.Name == "zh-Hans" ? zh : en;
    static bool Visible => !Main.gameMenu && !Main.mapFullscreen && !Main.ingameOptionsWindow
        && (Multiplayer ? !CharacterControl.AsAI : Config.I.AgentEnabled || JevHud.Enabled);

    public override void Load()
    {
        if (Main.dedServ) return;
        nextCamera = KeybindLoader.RegisterKeybind(Mod, "NextBotCamera", "None");
        talk = KeybindLoader.RegisterKeybind(Mod, "PushToTalk", "V");
        ui = new UserInterface();
        state = new PanelState();
        ui.SetState(state);
        On_ItemSlot.OverrideLeftClick += LinkInventoryItem;
    }

    public override void Unload()
    {
        CancelVoice();
        voiceClient?.Dispose();
        BotRosterIcons.Unload();
    }

    bool LinkInventoryItem(On_ItemSlot.orig_OverrideLeftClick orig, Item[] inv, int context, int slot)
    {
        if (Visible && Main.playerInventory && !Main.drawingPlayerChat && Main.mouseItem.IsAir
            && inv == Main.LocalPlayer.inventory && (uint)slot < inv.Length && !inv[slot].IsAir
            && Linking && state.InsertItem(inv[slot])) return true;
        return orig(inv, context, slot);
    }

    static bool Linking => Main.keyState.IsKeyDown(Keys.LeftAlt) || Main.keyState.IsKeyDown(Keys.RightAlt);

    public override void OnWorldUnload()
    {
        CancelVoice();
        inventoryWasOpen = false;
        blockedFrames = 0;
        reportedMovement = false;
        state?.CancelApiCheck();
        state?.Close();
        state?.ResetDrafts();
        speech.Clear();
        bots.Clear(); messages.Clear(); statuses.Clear(); notice = ""; refreshAt = 0; unread = false; messageVersion++;
    }

    public override void UpdateUI(GameTime time)
    {
        UpdateSpeech();
        if (!Visible) { state?.Unfocus(); return; }
        var currentViewport = PlayerInput.OriginalScreenSize / Main.UIScale;
        if (currentViewport != viewport)
        {
            viewport = currentViewport;
            ui?.Recalculate();
        }
        if (Multiplayer && Main.playerInventory && !inventoryWasOpen) ScheduleRosterRefresh();
        inventoryWasOpen = Main.playerInventory;
        if (Multiplayer && (state.Open || Main.playerInventory) && refreshAt != 0 && Main.GameUpdateCount >= refreshAt
            && AgentNetwork.Request(-1, "list", fromPanel: true))
            refreshAt = 0;
        var mouse = (Main.mouseX, Main.mouseY, Main.mouseLeft);
        try
        {
            Main.mouseX = (int)(PlayerInput.MouseX / Main.UIScale);
            Main.mouseY = (int)(PlayerInput.MouseY / Main.UIScale);
            Main.mouseLeft = PlayerInput.MouseInfo.LeftButton == ButtonState.Pressed;
            ui?.Update(time);
        }
        finally { (Main.mouseX, Main.mouseY, Main.mouseLeft) = mouse; }
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
    {
        int index = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
        if (index < 0) return;
        layers.Insert(index, new LegacyGameInterfaceLayer("TerraBlind: AI panel", () =>
        {
            if (Visible && !Main.hideUI)
            {
                DrawSpeech(Main.spriteBatch);
                ui?.Draw(Main.spriteBatch, Main._drawInterfaceGameTime);
                DrawVoice(Main.spriteBatch);
            }
            return true;
        }, InterfaceScaleType.UI));
    }

    internal static string DescribeStatus(Player player, string status)
    {
        if (player?.dead == true) return RespawnStatus(player);
        if (status.StartsWith("running ", StringComparison.Ordinal))
        {
            if (RecedingNav.DisplayGoal is { } goal)
                return T($"Heading to ({goal.X}, {goal.Y})", $"正在前往 ({goal.X}, {goal.Y})");
            if (status == "running act" && player != null && player.controlLeft != player.controlRight)
                return player.controlLeft ? T("Moving left", "正在向左走") : T("Moving right", "正在向右走");
        }
        return PanelState.PlayerStatus(status);
    }

    static string RespawnStatus(Player player)
    {
        if (player.ghost || player.respawnTimer <= 0) return T("Dead", "已死亡");
        int seconds = (player.respawnTimer + 59) / 60;
        return T($"Respawning in {seconds}s", $"{seconds} 秒后复活");
    }

    internal static void Record(int bot, bool sent, string text, bool conversation = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if ((sent || conversation) && !Multiplayer && HostedBot.GetPlayer(bot) is { } player)
            BotSettings.For(player).Remember(sent, text);
        AppendMessage(bot, sent, text);
    }

    internal static void AppendMessage(int bot, bool sent, string text)
    {
        messages.Add(new Message(bot, sent, text));
        if (messages.Count(message => message.Bot == bot) > 80)
            messages.RemoveAt(messages.FindIndex(message => message.Bot == bot));
        if (!sent) unread = true;
        messageVersion++;
    }

    internal static void RestoreChat(int slot, IEnumerable<(bool sent, string text)> entries)
    {
        messages.RemoveAll(entry => entry.Bot == slot);
        messages.AddRange(entries.TakeLast(80).Select(entry => new Message(slot, entry.sent, entry.text)));
        messageVersion++;
    }

    internal static bool Receive(string text, string request, bool attention = false)
    {
        if (request == "list" && ReadRoster(text))
        {
            notice = bots.Count == 0 ? T("No AI clients online.", "没有 AI 在线。") : "";
            return true;
        }
        if (text == "已解除绑定并停止 AI。")
        {
            notice = T("Unbound.", "已解绑。");
            ScheduleRosterRefresh();
            return true;
        }
        if (request.Length > 0 && (text == "目标 AI 不在线。" || text == "你没有绑定此 AI。"))
        {
            notice = T("Unavailable. Select an unbound character.", "角色已离线或被绑定，请重新选择。");
            ScheduleRosterRefresh();
            return true;
        }
        if (!text.StartsWith("AI[", StringComparison.Ordinal)) return false;
        int end = text.IndexOf("] ", StringComparison.Ordinal);
        if (end < 3 || !int.TryParse(text.AsSpan(3, end - 3), out int id)) return false;
        string content = text[(end + 2)..];
        if (attention)
        {
            notice = "";
            if (Multiplayer && (uint)id < Main.maxPlayers && Main.player[id] is { active: true } remote)
                SpeechComplete(remote, content);
            else
            {
                Record(id, false, content);
                AgentChat.DisplayAttention(id, content);
            }
            return true;
        }
        if (content.StartsWith("流程=", StringComparison.Ordinal))
        {
            statuses[id] = content;
            if (request == "bind") { notice = T("Refreshing owner…", "正在刷新绑定……"); ScheduleRosterRefresh(); }
            return request != "status";
        }
        if (content == "指令已交给内置 agent。")
        {
            notice = T("Instruction accepted.", "已收到指令。");
            return true;
        }
        Record(id, false, content);
        return true;
    }

    internal static bool MatchesReply(string text, string request, int bot)
    {
        if (!text.StartsWith("AI[", StringComparison.Ordinal)) return true;
        string prefix = $"AI[{bot}] ";
        if (!text.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string message = text[prefix.Length..];
        if (request is "bind" or "status") return message.StartsWith("流程=", StringComparison.Ordinal);
        if (request == "task") return message == "指令已交给内置 agent。";
        return request != "list" && !message.StartsWith("流程=", StringComparison.Ordinal);
    }

    internal static void RequestTimeout() => notice = T("Server did not reply.", "服务器未回复。");
    internal static void Notice(string text) => notice = text;
    internal static void ScheduleRosterRefresh()
    {
        if (refreshAt == 0) refreshAt = Main.GameUpdateCount + 1;
    }

    static bool ReadRoster(string text)
    {
        var found = new List<Bot>();
        const string ownerMarker = " 所有者=";
        if (text != "没有 AI 在线。")
        {
            int start = 0;
            while (start < text.Length)
            {
                int colon = text.IndexOf(':', start);
                if (colon < start || !int.TryParse(text.AsSpan(start, colon - start), out int id)
                    || id < 0 || id >= Main.maxPlayers) return false;
                string name = Main.player[id].name;
                string identity = name + ownerMarker;
                if (!text.AsSpan(colon + 1).StartsWith(identity, StringComparison.Ordinal)) return false;
                int ownerStart = colon + 1 + identity.Length;
                int end = text.IndexOf("; ", ownerStart, StringComparison.Ordinal);
                if (!int.TryParse(text.AsSpan(ownerStart, (end < 0 ? text.Length : end) - ownerStart), out int owner)) return false;
                found.Add(new Bot(id, name, owner));
                if (end < 0) break;
                start = end + 2;
            }
            if (found.Count == 0) return false;
        }
        foreach (var old in bots)
            if (!found.Any(bot => bot.Id == old.Id && bot.Name == old.Name && bot.Owner == old.Owner))
            {
                statuses.Remove(old.Id);
                messages.RemoveAll(m => m.Bot == old.Id);
                messageVersion++;
            }
        bots.Clear(); bots.AddRange(found.OrderBy(bot => bot.Id));
        return true;
    }

    static void Refresh()
    {
        if (AgentNetwork.Request(-1, "list", fromPanel: true))
        {
            refreshAt = 0;
            notice = T("Refreshing…", "正在刷新……");
        }
        else ScheduleRosterRefresh();
    }

    internal sealed partial class PanelState : UIState
    {
        static readonly Color Ink = new(17, 25, 43, 250);
        static readonly Color Frame = new(84, 111, 156);
        static readonly Color Accent = new(79, 168, 155);
        int fullWidth = 378, fullHeight = 466;
        int chatWidth = 320, chatHeight = 214;
        bool compact, choseSize;
        const int SummaryTop = 108;
        int PanelWidth => compact ? chatWidth : fullWidth;
        bool InputOnly => compact && chatHeight < 158;
        int PanelHeight => InputOnly ? 56 : compact ? chatHeight : fullHeight;
        int ChatBottom => PanelHeight - 65;
        int ChatWidth => PanelWidth - 60;
        UIElement body, handle, grip, upperGrip;
        static string hoverText;
        BotPortrait portrait;
        UITextPanel<string> sendButton, settingsButton, compactButton, closeButton;
        Vector2? resizeOffset, toggleOffset, toggleStart;
        bool toggleMoved;
        static string L(string key) => Language.GetTextValue("Mods.TerraBlind.AgentPanel." + key);
        const float ChatScale = .83f;
        static readonly TimeSpan InventoryReceiptDisplay = TimeSpan.FromSeconds(10);
        UIPanel window, chatSurface, removalConfirm;
        PanelText headline, healthText, contextText, taskText, status, decisionText, inventoryText, removalTitle;
        UIText decisionBasis;
        HealthBar healthBar;
        AddButton add;
        UITextPanel<string> binding, toggle, refresh, remove, teleport, opacityButton, pauseResume;
        UITextPanel<string> apiCheckButton, journalButton, copyButton, renameButton;
        Task<string> apiCheck;
        CancellationTokenSource apiCheckCancellation;
        UIList chat;
        UIScrollbar chatScrollbar;
        (bool Task, bool Decision, bool Basis, bool Inventory, bool PauseControl)? summaryLayout;
        readonly record struct DraftTarget(int Slot, string Identity);
        readonly Dictionary<DraftTarget, string> drafts = new();
        DraftField draft;
        Player removalTarget;
        int selected = -1, shownBot = int.MinValue, shownVersion = -1;
        ChatLine draftRow;
        string shownChatCulture;
        DraftTarget? draftBot;
        Vector2? windowPosition, dragOffset;
        double refreshActivityAt, highlightUntil;
        string lastActivity, lastDecision, compactLabel, inventoryDetail = "", fullActivity = "", fullReason = "";
        int opacity = 40;
        Bot Current => bots.FirstOrDefault(bot => bot.Id == selected && Main.player[bot.Id].active && Main.player[bot.Id].name == bot.Name);
        Player CurrentHosted => HostedBot.GetPlayer(selected) ?? HostedBot.Player;
        internal Player SelectedBot => !Multiplayer ? HostedBot.GetPlayer(selected) : null;
        internal int VoiceSlot => selected;
        static DraftTarget Recipient(Bot bot, Player hosted) => Multiplayer
            ? new(bot?.Id ?? -2, bot?.Name)
            : new(hosted?.whoAmI ?? -1, HostedBot.Identity(hosted));
        public bool Open { get; private set; }
        public Rectangle WindowBounds => window.GetDimensions().ToRectangle();

        static void Place(UIElement element, float x, float y, float width, float height)
        {
            element.Left.Set(x, 0); element.Top.Set(y, 0); element.Width.Set(width, 0); element.Height.Set(height, 0);
        }

        static readonly Color Slot = new(41, 62, 114);
        static readonly Color ActiveSlot = new(39, 131, 113);

        static void DrawSlot(SpriteBatch batch, Rectangle rect, Color color, bool hovered) =>
            Utils.DrawInvBG(batch, rect, hovered ? Color.Lerp(color, Color.White, .28f) : color * .92f);

        public class CenteredButton(string label, float scale) : UITextPanel<string>(label, scale)
        {
            protected override void DrawSelf(SpriteBatch batch)
            {
                if (!DrawPanel) DrawSlot(batch, GetDimensions().ToRectangle(), BackgroundColor, IsMouseHovering);
                base.DrawSelf(batch);
            }

            public override void Recalculate()
            {
                PaddingTop = Math.Max(0, (Height.Pixels - 16 * TextScale) / 2);
                base.Recalculate();
            }
        }

        static UITextPanel<string> Button(UIElement parent, string label, float x, float y, float width, Action press,
            Color? fill = null)
        {
            var button = new CenteredButton(label, .8f);
            Place(button, x, y, width, 27);
            button.SetPadding(0);
            button.DrawPanel = false;
            button.BackgroundColor = fill ?? Slot;
            button.OnLeftClick += (_, _) => press();
            parent?.Append(button);
            return button;
        }

        public override void OnInitialize()
        {
            Append(roster);
            toggle = Button(null, "AI", -12, -78, 46, () =>
            {
                if (!toggleMoved) Toggle();
            }, ActiveSlot);
            toggle.HAlign = toggle.VAlign = 1;
            toggle.OnLeftMouseDown += (evt, _) =>
            {
                toggleStart = evt.MousePosition;
                toggleMoved = false;
                toggleOffset = evt.MousePosition - toggle.GetDimensions().Position();
            };
            window = new UIPanel { BackgroundColor = Ink * (opacity / 100f), BorderColor = Frame };
            Place(window, -12, -110, PanelWidth, PanelHeight);
            window.HAlign = window.VAlign = 1;
            body = new UIElement();
            body.Width.Set(0, 1);
            body.Height.Set(0, 1);
            window.Append(body);
            portrait = new BotPortrait { IgnoresMouseInteraction = true };
            Place(portrait, 0, 0, 74, 70);
            body.Append(portrait);
            handle = new UIElement();
            handle.OnLeftMouseDown += (evt, item) =>
            {
                if (botName == null) StartMove(evt, item);
            };
            body.Append(handle);
            headline = new PanelText(.9f);
            handle.Append(headline);
            Vector2 pressedAt = default;
            headline.OnLeftMouseDown += (evt, _) => pressedAt = evt.MousePosition;
            headline.OnLeftClick += (evt, _) =>
            {
                if (Vector2.DistanceSquared(pressedAt, evt.MousePosition) > 16) return;
                if (Multiplayer) Cycle(1);
                else if (CurrentHosted is { } player) EditName(player);
            };
            compactButton = Button(body, "-", 0, 0, 27, ToggleCompact);
            closeButton = Button(body, "×", 326, 0, 27, Close);
            healthBar = new HealthBar { IgnoresMouseInteraction = true };
            healthText = new PanelText(.72f) { TextColor = new Color(180, 210, 222), IgnoresMouseInteraction = true };
            contextText = new PanelText(.72f) { TextColor = new Color(180, 210, 222) };
            binding = Button(body, "", 0, 0, 83, Bind);
            refresh = Button(body, T("Refresh", "刷新"), 0, 0, 83, Refresh);
            remove = Button(body, "", 270, 53, 83, () =>
            {
                if (CurrentHosted is not { } player) return;
                bool swarm = HostedBot.IsSwarm(player);
                Dialog(swarm ? L("Roster.DropOne") : T($"Save and dismiss {player.name}?", $"保存 {player.name} 并离队？"));
                removalTarget = player;
                Button(removalConfirm, swarm ? L("Roster.Dismiss") : T("Save & leave", "保存并离队"), 0, 34, 150, ConfirmRemoval);
                Button(removalConfirm, T("Cancel", "取消"), 158, 34, 150, CloseRemoval);
                removalConfirm.Recalculate();
            }, new Color(91, 52, 67));
            teleport = Button(body, "", 0, 86, 129, () =>
            {
                if (!HostedBotMapLayer.TryTeleport(CurrentHosted))
                    notice = T("Teleport unavailable.", "当前无法传送。");
            });
            settingsButton = Button(body, "", 0, 0, 85, OpenSettings);
            journalButton = Button(body, "", 192, 86, 53, () =>
            {
                if (CurrentHosted == null) return;
                OpenSettings();
                ShowJournal(false);
            });
            add = new AddButton();
            add.OnLeftClick += (_, _) => ShowCharacters();
            body.Append(add);
            taskText = SummaryLine(117);
            status = SummaryLine(138);
            status.IgnoresMouseInteraction = false;
            pauseResume = Button(body, T("Pause", "暂停"), 264, 137, 89, ToggleTaskPause);
            pauseResume.Height.Set(21, 0);
            pauseResume.SetPadding(0);
            decisionText = SummaryLine(159);
            decisionBasis = new UIText("", .73f) { TextOriginX = 0, TextOriginY = 0,
                TextColor = new Color(202, 211, 224) };
            Place(decisionBasis, 2, 180, 348, 38);
            body.Append(decisionBasis);
            inventoryText = SummaryLine(214);
            inventoryText.IgnoresMouseInteraction = false;
            inventoryText.TextColor = new Color(180, 210, 222);
            chatSurface = new UIPanel { BackgroundColor = new Color(10, 16, 31, 164) * (opacity / 100f), BorderColor = new Color(48, 64, 92) };
            chatSurface.SetPadding(8);
            Place(chatSurface, 0, 222, 353, 159);
            body.Append(chatSurface);
            chat = new UIList { ListPadding = 5, ManualSortMethod = _ => { } };
            Place(chat, 0, 0, ChatWidth, 143);
            chatScrollbar = new UIScrollbar();
            Place(chatScrollbar, 321, 0, 15, 143);
            chat.SetScrollbar(chatScrollbar);
            chatSurface.Append(chat); chatSurface.Append(chatScrollbar);
            draft = new DraftField(Send);
            Place(draft, 0, 390, 264, 31); body.Append(draft);
            sendButton = Button(body, "", 272, 392, 81, Send, ActiveSlot);
            removalConfirm = new UIPanel { BackgroundColor = new Color(21, 32, 56), BorderColor = Frame };
            Place(removalConfirm, 0, 105, 338, 105);
            removalTitle = new PanelText(.84f);
            Place(removalTitle, 0, 0, 312, 22);
            removalConfirm.Append(removalTitle);
            grip = new ResizeGrip();
            Place(grip, 10, 10, 16, 16);
            grip.HAlign = grip.VAlign = 1;
            grip.OnLeftMouseDown += (evt, _) =>
            {
                windowPosition = window.GetDimensions().Position();
                resizeOffset = evt.MousePosition - new Vector2(PanelWidth, PanelHeight);
            };
            window.Append(grip);
            upperGrip = new UIElement();
            Place(upperGrip, -10, -10, 26, 26);
            upperGrip.OnLeftMouseDown += StartMove;
            window.Append(upperGrip);
            Reflow();
        }

        sealed class ResizeGrip : UIElement
        {
            protected override void DrawSelf(SpriteBatch batch)
            {
                var box = GetDimensions().ToRectangle();
                for (int i = 0; i < 3; i++)
                {
                    int x = HAlign == 0 ? box.Left + 3 + i * 4 : box.Right - 5 - i * 4;
                    int y = VAlign == 0 ? box.Top + 3 : box.Bottom - 5;
                    var color = IsMouseHovering ? Color.White : Frame;
                    batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(x, y, 2, 2), color);
                    if (i > 0) batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(HAlign == 0 ? box.Left + 3 : box.Right - 5, y + (VAlign == 0 ? 4 : -4) * i, 2, 2), color);
                }
            }
        }

        void StartMove(UIMouseEvent evt, UIElement _) => dragOffset = evt.MousePosition - window.GetDimensions().Position();

        void ToggleCompact()
        {
            CloseRemoval();
            EndRename();
            var box = window.GetDimensions();
            var bounds = GetInnerDimensions();
            if (InputOnly) chatHeight = 214;
            else compact = !compact;
            choseSize = true;
            chatSurface.BackgroundColor = compact ? Color.Transparent : new Color(10, 16, 31, 164) * (opacity / 100f);
            compactButton.SetText(compact ? "+" : "-");
            var position = windowPosition ?? box.Position();
            if (box.Center().X > bounds.Center().X) position.X += box.Width - PanelWidth;
            if (box.Center().Y > bounds.Center().Y) position.Y += box.Height - PanelHeight;
            if (windowPosition.HasValue) windowPosition = position;
            Reflow();
        }

        void Reflow()
        {
            int w = PanelWidth - 25;
            int start = compact ? 0 : 78;
            int labelWidth = w - start - (Multiplayer ? 62 : compact ? 110 : 99);
            Place(handle, start, 0, labelWidth, 27);
            Place(headline, 0, 3, labelWidth, 21);
            if (botName != null)
            {
                Place(botName, 0, 0, labelWidth - 54, 27);
                Place(renameButton, labelWidth - 50, 0, 50, 27);
            }
            Place(compactButton, InputOnly ? w - 30 : w - 58, InputOnly ? 2 : 0, 27, 27);
            Place(closeButton, w - 27, 0, 27, 27);
            Place(healthBar, 78, 39, w - 201, 9);
            Place(healthText, w - 116, 33, 116, 20);
            if (compact) Place(contextText, w - 108, 5, 48, 18);
            else Place(contextText, 78, 51, w - 78, 18);
            int cell = Multiplayer ? (w - 12) / 3 : (w - 24) / 5;
            Place(settingsButton, 0, 72, cell, 27);
            Place(journalButton, cell + 6, 72, cell, 27);
            Place(teleport, (cell + 6) * 2, 72, cell, 27);
            Place(binding, Multiplayer ? cell + 6 : (cell + 6) * 3, 72, cell, 27);
            Place(refresh, (cell + 6) * 2, 72, cell, 27);
            Place(remove, (cell + 6) * 4, 72, cell, 27);
            Place(add, w - 93, 0, 27, 27);
            Place(taskText, 2, SummaryTop, w - 4, 18);
            pauseResume.Left.Set(w - 89, 0);
            decisionText.Width.Set(w - 4, 0);
            decisionBasis.Width.Set(w - 5, 0);
            inventoryText.Width.Set(w - 4, 0);
            chatSurface.Width.Set(w, 0);
            if (chat.Width.Pixels != ChatWidth) shownChatCulture = null;
            chat.Width.Set(ChatWidth, 0);
            chatScrollbar.Left.Set(ChatWidth + 3, 0);
            Place(draft, 0, ChatBottom + 9, InputOnly ? w - 37 : w - 99, 31);
            Place(sendButton, w - 91, ChatBottom + 11, 81, 27);
            removalConfirm.HAlign = .5f;
            window.Width.Set(PanelWidth, 0);
            window.Height.Set(PanelHeight, 0);
            summaryLayout = null;
            fullReason = "";
            refreshActivityAt = 0;
            window.Recalculate();
        }

        static void Hint(string text) => hoverText = string.Join("\n", Wrap(text, 340, 1f));

        public override void Draw(SpriteBatch batch)
        {
            base.Draw(batch);
            if (hoverText != null) Main.instance.MouseText(hoverText);
            if (Open && Main.hasFocus && !Main.drawingPlayerChat && Main.CurrentInputTextTakerOverride is DraftField field)
            {
                var box = field.GetDimensions();
                float x = box.X + box.Width / 2;
                float y = box.Y >= 36 ? box.Y - 4 : box.Y + box.Height + 36;
                Main.instance.DrawWindowsIMEPanel(new Vector2(x, y), x / GetDimensions().Width);
            }
        }

        void UpdateGeometry(Vector2 mouse)
        {
            if (!Main.mouseLeft || !Main.hasFocus) dragOffset = toggleOffset = resizeOffset = null;
            var bounds = GetInnerDimensions();
            var size = new Vector2(bounds.Width, bounds.Height);
            if (!Multiplayer || !Main.playerInventory)
            {
                toggleOffset = null;
                if (toggle.Parent != null) toggle.Remove();
            }
            else if (toggle.Parent == null)
            {
                Append(toggle);
                toggle.Recalculate();
            }
            if (removalConfirm.Parent == this && !HostedBot.InventoryVisible) CloseRemoval();
            if (dragOffset != null || resizeOffset != null || toggleOffset != null
                || removalConfirm.Parent == this && removalConfirm.ContainsPoint(mouse)
                || Open && window.ContainsPoint(mouse) && (!compact || CompactControlAt(mouse))
                || toggle.Parent != null && toggle.ContainsPoint(mouse))
                Main.LocalPlayer.mouseInterface = true;
            if (toggleOffset != null && Vector2.DistanceSquared(mouse, toggleStart.Value) > 9)
                toggleMoved = true;
            if (toggle.Parent != null && (toggleMoved && toggleOffset != null || toggle.HAlign == 0))
            {
                var p = Vector2.Clamp(toggleOffset.HasValue ? mouse - toggleOffset.Value : toggle.GetDimensions().Position(),
                    Vector2.Zero, Vector2.Max(Vector2.Zero, size - new Vector2(toggle.Width.Pixels, 27)));
                if (toggle.HAlign != 0 || p != toggle.GetDimensions().Position())
                {
                    toggle.HAlign = toggle.VAlign = 0;
                    toggle.Left.Set(p.X, 0);
                    toggle.Top.Set(p.Y, 0);
                    toggle.Recalculate();
                }
            }
            if (!Open)
            {
                if (toggle.Parent != null && toggle.IsMouseHovering) Hint(L("ToggleHelp"));
                return;
            }
            if (grip.IsMouseHovering) Hint(compact ? T("Resize · drag up for input only", "调整大小 · 向上拖至仅留输入框") : L("Resize"));
            if (upperGrip.IsMouseHovering) Hint(L("Move"));
            if (resizeOffset is Vector2 anchor)
            {
                var requested = mouse - anchor;
                var available = size - windowPosition.Value;
                int minWidth = compact ? 260 : 378, minHeight = compact ? 56 : 446;
                int width = Math.Clamp((int)requested.X, minWidth, Math.Max(minWidth, (int)available.X));
                int height = Math.Clamp((int)requested.Y, minHeight, Math.Max(minHeight, (int)available.Y));
                if (compact && height < 158) height = 56;
                if (width != PanelWidth || height != PanelHeight)
                {
                    if (compact) (chatWidth, chatHeight) = (width, height);
                    else (fullWidth, fullHeight) = (width, height);
                    Reflow();
                }
            }
            var desired = dragOffset is Vector2 offset ? mouse - offset : windowPosition ?? size - new Vector2(PanelWidth + 12, PanelHeight + 110);
            var position = Vector2.Clamp(desired, Vector2.Zero, Vector2.Max(Vector2.Zero, size - new Vector2(PanelWidth, PanelHeight)));
            if (dragOffset != null || resizeOffset != null) windowPosition = position;
            if (window.GetDimensions().Position() == position) return;
            window.HAlign = window.VAlign = 0;
            window.Left.Set(position.X, 0);
            window.Top.Set(position.Y, 0);
            window.Recalculate();
        }

        bool CompactControlAt(Vector2 mouse)
        {
            if (grip.ContainsPoint(mouse) || upperGrip.ContainsPoint(mouse)) return true;
            foreach (var control in body.Children)
                if (control != status && control != chatSurface && !control.IgnoresMouseInteraction && control.ContainsPoint(mouse))
                    return true;
            return !InputOnly && chatScrollbar.ContainsPoint(mouse);
        }

        UIElement settingsPage;
        DraftField persona, botName;
        Player settingsPlayer;
        PanelText settingsNotice;
        UIList settingsText;
        bool journalOpen;
        Task<JsonArray> skillIndex;
        PanelText followStatus;
        string settingsContent;

        void CloseSettings()
        {
            if (settingsPage == null) return;
            journalOpen = false;
            skillIndex = null;
            EndBattleEdit();
            CloseRemoval();
            CancelApiCheck();
            persona?.Unfocus();
            persona = null;
            settingsPage.Remove();
            settingsPage = null;
            settingsPlayer = null;
            notice = "";
            window.Append(body);
            window.Append(grip);
            window.Append(upperGrip);
            refreshActivityAt = 0;
        }

        bool renamePending;

        void EditName(Player player)
        {
            if (botName != null) return;
            draft.Unfocus();
            CloseRemoval();
            headline.Remove();
            botName = new DraftField(() => renamePending = true, L("Name"));
            botName.SetText(player.name);
            handle.Append(botName);
            renameButton = Button(handle, L("Save"), 0, 0, 50, () => renamePending = true, ActiveSlot);
            Reflow();
            botName.FocusInput();
        }

        void EndRename()
        {
            if (botName == null) return;
            botName.Unfocus();
            botName.Remove();
            renameButton.Remove();
            botName = null;
            renamePending = false;
            handle.Append(headline);
        }

        void UpdateRename(Vector2 mouse)
        {
            if (botName == null) return;
            if (SelectedBot is not { } player) { EndRename(); return; }
            if (!renamePending)
            {
                if (Main.CurrentInputTextTakerOverride != botName && !renameButton.ContainsPoint(mouse)) EndRename();
                return;
            }
            renamePending = false;
            var name = botName.Text.Trim();
            if (!BotSettings.ValidName(name)) notice = L("InvalidName");
            else if (BotSettings.NameTaken(player, name)) notice = L("NameTaken");
            else if (!BotSettings.For(player).SaveIdentity(name, null)) notice = L("SaveFailed");
            else { notice = ""; EndRename(); return; }
            botName.FocusInput();
        }

        void OpenSettings()
        {
            EndRename();
            CloseRemoval();
            draft.Unfocus();
            body.Remove();
            grip.Remove();
            upperGrip.Remove();
            settingsPlayer = Multiplayer ? null : CurrentHosted;
            notice = "";
            settingsPage = new UIElement();
            settingsPage.Width.Set(0, 1);
            settingsPage.Height.Set(0, 1);
            window.Append(settingsPage);
            BuildSettings();
        }

        void BuildSettings()
        {
            persona?.Unfocus();
            settingsPage.RemoveAllChildren();
            settingsContent = null;
            followStatus = null;
            var options = BotSettings.For(settingsPlayer);
            int w = PanelWidth - 25;
            var title = new PanelText(.85f);
            Place(title, 2, 4, w - 86, 22);
            title.SetText(settingsPlayer?.name ?? "TerraBlind");
            title.OnLeftMouseDown += StartMove;
            settingsPage.Append(title);
            Button(settingsPage, L("Back"), w - 78, 0, 78, CloseSettings);
            void Row(int y, string label, string value, string help, Action change)
            {
                var name = new PanelText(.78f) { TextColor = Accent };
                Place(name, 2, y + 3, 102, 21);
                name.SetText(label);
                settingsPage.Append(name);
                var button = Button(settingsPage, FitLine(value, w - 122, .8f), 108, y, w - 108, () =>
                {
                    if (change == null || CurrentHosted != settingsPlayer) return;
                    CancelApiCheck();
                    notice = "";
                    change();
                    options.Save();
                    BuildSettings();
                });
                button.OnUpdate += item => { if (item.IsMouseHovering) Hint(value + "\n" + help); };
            }

            if (settingsPlayer != null)
            {
                var modeLabel = new PanelText(.78f) { TextColor = Accent };
                Place(modeLabel, 2, 39, 92, 21);
                modeLabel.SetText(L("Mode"));
                settingsPage.Append(modeLabel);
                int cell = (w - 98) / 2;
                for (int index = 0; index < 2; index++)
                {
                    int mode = index;
                    var labelText = L(mode == 0 ? "Standby" : "Companion");
                    var choice = Button(settingsPage, labelText, 98 + mode * cell, 36, cell - 3, () =>
                    {
                        if (CurrentHosted != settingsPlayer) return;
                        if (options.Mode != mode)
                        {
                            options.Mode = mode;
                            options.Save();
                        }
                        if (mode == 1) NativeAgent.Companion.RetryFollow(settingsPlayer);
                        BuildSettings();
                    }, options.Mode == mode ? ActiveSlot : null);
                    choice.OnUpdate += item => { if (item.IsMouseHovering) Hint(L("ModeHelp")); };
                }
                Row(69, L("Chat"), L(options.Talk switch { 0 => "QuietMode", 2 => "TalkativeMode", _ => "NormalMode" }),
                    L("ChatHelp"), () => options.Talk = (options.Talk + 1) % 3);
                string source = options.Backend switch
                {
                    -2 => L("Inherited") + " · ",
                    -1 => "",
                    0 => L("DefaultApi") + " · ",
                    _ => options.Backend == int.MaxValue ? "" : $"API {options.Backend} · "
                };
                Row(102, L("Backend"), source + options.BackendLabel,
                    L("BackendHelp"), () => options.Backend = options.Backend >= (Config.I.AgentApiProfiles?.Count ?? 0) ? -2 : options.Backend + 1);
                if (Config.I.AgentDecisionEnabled)
                    Row(135, "Decision", options.Decision switch { 1 => L("Off"), 2 => "TypeSafe", 3 => "OpenAI", _ => L("Inherited") },
                        L("DecisionHelp"), () => options.Decision = (options.Decision + 1) % 4);
                else
                    Row(135, "Decision", L("DecisionDisabled"), L("DecisionDisabledHelp"), null);
                var label = new PanelText(.78f) { TextColor = Accent };
                Place(label, 2, 174, w - 4, 20);
                label.SetText(L("Persona"));
                settingsPage.Append(label);
                void SavePersona()
                {
                    if (settingsPlayer == null || CurrentHosted != settingsPlayer) return;
                    if (!options.SaveIdentity(settingsPlayer.name, persona.Text.Trim())) { notice = L("SaveFailed"); return; }
                    persona.Unfocus();
                    notice = L("Saved");
                }
                string previousDraft = persona?.Text ?? options.Persona ?? "";
                persona = new DraftField(SavePersona, L("DefaultPersona"));
                Place(persona, 0, 200, w - 78, 29);
                persona.SetText(previousDraft);
                settingsPage.Append(persona);
                Button(settingsPage, L("Save"), w - 72, 201, 72, SavePersona, ActiveSlot);
                followStatus = new PanelText(.75f) { TextColor = Accent };
                Place(followStatus, 0, 242, w - 158, 22);
                settingsPage.Append(followStatus);
                void BuffToggle(bool fromPlayer, bool enabled, int x)
                {
                    string label = fromPlayer ? T("Give buffs", "分享给 Bot") : T("Receive buffs", "接收 Bot 增益");
                    var toggle = Button(settingsPage, label + " · " + (enabled ? T("On", "开") : T("Off", "关")),
                        x, 271, (w - 6) / 2, () =>
                        {
                            if (CurrentHosted != settingsPlayer) return;
                            if (fromPlayer) options.SharePlayerBuffs = !enabled;
                            else options.ShareBotBuffs = !enabled;
                            options.Save();
                            BuildSettings();
                        }, enabled ? ActiveSlot : null);
                    toggle.OnUpdate += item =>
                    {
                        if (item.IsMouseHovering) Hint(fromPlayer
                            ? T("Share your buffs with this bot.", "将你的增益分享给这个 Bot。")
                            : T("Receive buffs from this bot.", "接收这个 Bot 的增益。"));
                    };
                }
                BuffToggle(true, options.SharePlayerBuffs, 0);
                BuffToggle(false, options.ShareBotBuffs, (w + 6) / 2);
            }
            opacityButton = Button(settingsPage, L("Opacity") + " " + opacity + "%", w - 153, 237, 153, CycleOpacity);
            settingsText = new UIList { ManualSortMethod = _ => { } };
            int top = settingsPlayer == null ? 40 : 305;
            int bottom = PanelHeight - 99;
            if (settingsPlayer == null) opacityButton.Top.Set(202, 0);
            Place(settingsText, 2, top, w - 28, settingsPlayer == null ? 150 : bottom - top);
            var scroll = new UIScrollbar();
            Place(scroll, w - 18, top, 15, settingsText.Height.Pixels);
            settingsText.SetScrollbar(scroll);
            settingsPage.Append(settingsText);
            settingsPage.Append(scroll);
            if (!Multiplayer)
            {
                apiCheckButton = Button(settingsPage, L("Test"), 0, bottom + 6, (w - 6) / 2, StartBackendCheck);
                apiCheckButton.OnUpdate += item =>
                {
                    if (item.IsMouseHovering) Hint(L(options.UseCodex ? "CheckCodex" : "CheckApi"));
                };
            }
            copyButton = Button(settingsPage, L("Copy"), (w + 6) / 2, bottom + 6, (w - 6) / 2, CopySupportInfo);
            copyButton.OnUpdate += item => { if (item.IsMouseHovering) Hint(L("CopyHelp")); };
            if (!Multiplayer)
            {
                copyButton.Remove();
                apiCheckButton.Width.Set(w, 0);
            }
            settingsNotice = new PanelText(.75f) { TextColor = Accent };
            Place(settingsNotice, 2, bottom + 43, w - 4, 22);
            settingsPage.Append(settingsNotice);
            settingsPage.Recalculate();
        }

        static string DecisionLabel(Player player, out bool missing)
        {
            missing = false;
            if (!Config.I.AgentDecisionEnabled || BotSettings.For(player).Decision == 1) return L("Off");
            var service = DecisionBackend.For(player);
            missing = string.IsNullOrWhiteSpace(service.Key);
            if (missing) return L("MissingDecision");
            return service.UsesOpenAi ? "OpenAI" : "TypeSafe";
        }

        static string DecisionDetails()
        {
            var (openAi, typeSafe) = DecisionBackend.Usage;
            return L("DecisionScope") + $"\nOpenAI × {openAi} · TypeSafe × {typeSafe}";
        }

        void UpdateSettings()
        {
            var options = BotSettings.For(settingsPlayer);
            if (journalOpen)
            {
                updateBattlePage?.Invoke();
                if (skillIndex is { IsCompleted: true } result)
                {
                    skillIndex = null;
                    _ = result.Exception;
                    SetPageText(result.IsCompletedSuccessfully ? DescribeSkills(result.Result) : L("SkillError"));
                }
                return;
            }
            if (followStatus != null)
            {
                followStatus.SetText(L(options.Mode == 1 ? NativeAgent.Companion.FollowStatus(settingsPlayer) : "Standby"));
                followStatus.ShowOverflow(new Vector2(Main.mouseX, Main.mouseY));
            }
            string personality = persona?.Text;
            if (string.IsNullOrWhiteSpace(personality))
                personality = options.EffectivePersona == Config.DefaultAgentPersona ? L("PersonaDescription") : options.EffectivePersona;
            string content = settingsPlayer == null ? L(Multiplayer ? "Remote" : "NeedBot")
                : personality;
            SetPageText(content);
            if (notice.Length != 0 || Multiplayer)
            {
                settingsNotice.SetText(notice.Length != 0 ? notice : L("Diagnostics"));
                settingsNotice.ShowOverflow(new Vector2(Main.mouseX, Main.mouseY));
                return;
            }
            var (openAi, typeSafe) = DecisionBackend.Usage;
            settingsNotice.SetText($"Decision · {DecisionLabel(settingsPlayer, out _)} · {L("AllBots")} × {openAi + typeSafe}");
            if (settingsNotice.IsMouseHovering) Hint(settingsNotice.FullText + "\n" + DecisionDetails() + "\n" + L("DecisionHelp"));
        }

        void SetPageText(string content)
        {
            if (settingsContent != content)
            {
                settingsContent = content;
                settingsText.Clear();
                var wrapped = string.Join("\n", Wrap(content, settingsText.Width.Pixels - 8, .77f));
                var text = new UIText(wrapped, .77f) { TextOriginX = 0, TextOriginY = 0 };
                text.Width.Set(0, 1);
                text.Height.Set(FontAssets.MouseText.Value.MeasureString(wrapped).Y * .77f + 6, 0);
                settingsText.Add(text);
                settingsText.ViewPosition = 0;
            }
        }

        void JournalTabs(string active)
        {
            EndBattleEdit();
            journalOpen = true;
            skillIndex = null;
            settingsPage.RemoveAllChildren();
            settingsContent = null;
            int w = PanelWidth - 25, cell = (w - 82) / 3;
            Button(settingsPage, L("Skills"), 0, 0, cell, () => ShowJournal(false), active == "Skills" ? ActiveSlot : null);
            Button(settingsPage, L("Memory"), cell + 6, 0, cell, () => ShowJournal(true), active == "Memory" ? ActiveSlot : null);
            Button(settingsPage, B("Bestiary"), 2 * (cell + 6), 0, cell, () => ShowBestiary(), active == "Bestiary" ? ActiveSlot : null);
            Button(settingsPage, L("Back"), w - 64, 0, 64, CloseSettings);
        }

        void JournalText(int top, int height)
        {
            int w = PanelWidth - 25;
            Place(settingsText, 2, top, w - 28, height);
            var scroll = new UIScrollbar();
            Place(scroll, w - 18, top, 15, height);
            settingsText.SetScrollbar(scroll);
            settingsPage.Append(settingsText);
            settingsPage.Append(scroll);
        }

        void ShowJournal(bool memory)
        {
            JournalTabs(memory ? "Memory" : "Skills");
            int w = PanelWidth - 25;
            var hint = new PanelText(.76f) { TextColor = Accent };
            Place(hint, 2, 39, w - 4, 22);
            hint.SetText(L(memory ? "MemoryHelp" : "SkillHelp"));
            hint.OnLeftMouseDown += StartMove;
            settingsPage.Append(hint);
            var options = BotSettings.For(settingsPlayer);
            bool travel = memory && (options.NeverRecall || options.RejoinAfterDeath.HasValue || options.NoRecall || options.Rejoin.HasValue);
            int height = PanelHeight - (memory ? 133 : 96) - (travel ? 34 : 0);
            JournalText(travel ? 102 : 68, height);
            if (memory)
            {
                if (travel)
                {
                    void RemoveRule(string recall, string rejoin)
                    {
                        if (CurrentHosted != settingsPlayer) return;
                        if (!options.UpdateTravel(recall, rejoin)) { hint.SetText(L("TravelSaveFailed")); return; }
                        ShowJournal(true);
                    }
                    int half = (w - 6) / 2;
                    if (options.NeverRecall || options.NoRecall)
                        Button(settingsPage, L(options.NeverRecall ? "RemoveNoRecall" : "RemoveTripRecall"), 0, 66, half,
                            () => RemoveRule("allow", null));
                    if (options.Rejoin is bool teleport)
                        Button(settingsPage, L(options.RejoinAfterDeath.HasValue ? teleport ? "RemoveRejoin" : "RemoveWalk"
                            : teleport ? "RemoveTripRejoin" : "RemoveTripWalk"), half + 6, 66, half,
                            () => RemoveRule(null, "reset"));
                }
                string world = NativeAgent.WorldKey;
                var entries = options.Recent.AsEnumerable().Reverse().Select(t =>
                    (t.Sent ? T("You", "你") : settingsPlayer.name) +
                    (t.World == world ? "" : " · " + L(t.World == null ? "UnknownWorld" : "OtherWorld")) + "\n" + t.DisplayText);
                SetPageText(options.Recent.Count == 0 ? L("Empty") : string.Join("\n\n", entries));
                if (options.Recent.Count > 0)
                    Button(settingsPage, L("Forget"), 0, PanelHeight - 57, w, () =>
                    {
                        settingsPage.RemoveAllChildren();
                        Dialog(L("ForgetQuestion"), 104);
                        settingsPage.Append(removalConfirm);
                        Button(removalConfirm, L("Confirm"), 0, 36, 150, () =>
                        {
                            if (CurrentHosted == settingsPlayer) options.ClearMemory();
                            CloseRemoval();
                            ShowJournal(true);
                        }, new Color(91, 52, 67));
                        Button(removalConfirm, T("Cancel", "取消"), 158, 36, 150, () => { CloseRemoval(); ShowJournal(true); });
                        settingsPage.Recalculate();
                    }, new Color(91, 52, 67));
            }
            else
            {
                SetPageText(L("LoadingSkills"));
                var library = new ScriptLibrary(System.IO.Path.Combine(Main.SavePath, "TerraBlindAgent", "programs"));
                skillIndex = Task.Run(() => library.SavedIndex());
            }
            settingsPage.Recalculate();
        }

        static string DescribeSkills(JsonArray skills) => skills.Count == 0 ? L("NoSkills") :
            string.Join("\n\n", skills.Select(skill =>
            {
                string title = skill["name"] + " · v" + skill["revision"];
                if (skill["combat"] is JsonObject moves)
                    title += " · " + string.Join(" / ", moves.Select(m => m.Key switch
                    {
                        "primary" => T("Primary", "主攻击"), "secondary" => T("Secondary", "副攻击"), _ => m.Key
                    }));
                return title + "\n" + (skill["usage"]?.ToString() ?? L("NoDescription"));
            }));

        internal static IEnumerable<string> Wrap(string text, float width, float scale, bool linked = false)
        {
            var font = FontAssets.MouseText.Value;
            foreach (string paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                int[] stops = StringInfo.ParseCombiningCharacters(paragraph);
                if (stops.Length == 0) yield return "";
                int Offset(int i) => i == stops.Length ? paragraph.Length : stops[i];
                for (int start = 0; start < stops.Length;)
                {
                    int end = start + 1, space = -1;
                    while (end < stops.Length)
                    {
                        if (char.IsWhiteSpace(paragraph[Offset(end)])) space = end;
                        string candidate = paragraph[Offset(start)..Offset(end + 1)];
                        if ((linked ? ItemText.Measure(candidate) : font.MeasureString(candidate).X) * scale > width) break;
                        end++;
                    }
                    if (end < stops.Length && space > start) end = space;
                    string line = paragraph[Offset(start)..Offset(end)].TrimEnd();
                    yield return linked ? line : FitLine(line, width, scale);
                    start = end;
                    while (start < stops.Length && char.IsWhiteSpace(paragraph[Offset(start)])) start++;
                }
            }
        }

        static string FitLine(string text, float width, float scale)
        {
            var font = FontAssets.MouseText.Value;
            if (font.MeasureString(text).X * scale <= width) return text;
            const string ellipsis = "…";
            if (font.MeasureString(ellipsis).X * scale > width) return "";
            int[] positions = StringInfo.ParseCombiningCharacters(text);
            int low = 0, high = positions.Length - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (font.MeasureString(text[..positions[mid]] + ellipsis).X * scale <= width) low = mid;
                else high = mid - 1;
            }
            return text[..positions[low]].TrimEnd() + ellipsis;
        }

        sealed class PanelText : UIText
        {
            public string FullText { get; private set; } = "";
            readonly float scale;
            float fittedWidth = -1;

            public PanelText(float scale) : base("", scale)
            {
                this.scale = scale;
                TextOriginX = 0;
            }

            public new void SetText(string text)
            {
                if (FullText == text && fittedWidth == Width.Pixels) return;
                FullText = text;
                fittedWidth = Width.Pixels;
                base.SetText(FitLine(text.Replace('\r', ' ').Replace('\n', ' '), Math.Max(0, fittedWidth - 4), scale));
            }

            public override void Recalculate()
            {
                SetText(FullText);
                base.Recalculate();
            }

            public void ShowOverflow(Vector2 mouse)
            {
                if (Parent != null && Text != FullText && ContainsPoint(mouse))
                    Hint(FullText);
            }
        }

        sealed class ChatLine : UIElement
        {
            readonly string wrapped;
            readonly ItemText links;
            readonly Color color;
            public Message Entry { get; }

            public ChatLine(Message entry, int width)
            {
                Entry = entry;
                color = entry.Sent ? new Color(147, 220, 207) : new Color(225, 234, 246);
                string text = entry.Sent ? T("You  ", "你  ") + entry.Text : "AI  " + AgentChat.DisplayText(entry.Text);
                links = ItemText.Parse(text);
                wrapped = string.Join("\n", Wrap(links?.Text ?? text, width - 6, ChatScale, links != null));
                var font = FontAssets.MouseText.Value;
                Height.Set(Math.Max(font.LineSpacing, font.MeasureString(links == null ? wrapped : wrapped.Replace(ItemText.Icon, 'M')).Y) * ChatScale + 6, 0);
                Width.Set(0, 1);
                IgnoresMouseInteraction = true;
            }

            protected override void DrawSelf(SpriteBatch batch)
            {
                var at = GetDimensions().Position() + new Vector2(2, 2);
                if (links == null) Utils.DrawBorderString(batch, wrapped, at, color, ChatScale);
                else links.Draw(batch, wrapped, at, color, ChatScale);
            }
        }

        void CycleOpacity()
        {
            opacity = opacity == 0 ? 100 : Math.Max(0, opacity - 15);
            window.BackgroundColor = Ink * (opacity / 100f);
            window.BorderColor = Frame * Math.Min(1f, opacity / 40f);
            chatSurface.BorderColor = new Color(48, 64, 92) * Math.Min(1f, opacity / 40f);
            chatSurface.BackgroundColor = new Color(10, 16, 31, 164) * (opacity / 100f);
            opacityButton.SetText(L("Opacity") + $" {opacity}%");
        }

        void CopySupportInfo()
        {
            Platform.Get<IClipboard>().Value = SupportInfo();
            notice = T("Copied version and mod details.", "已复制版本和模组信息。");
            refreshActivityAt = 0;
        }

        void StartBackendCheck()
        {
            if (Multiplayer || apiCheck != null) return;
            apiCheckCancellation = new CancellationTokenSource();
            notice = BotSettings.For(settingsPlayer).UseCodex ? T("Checking Codex…", "正在检查 Codex…") : T("Testing API…", "正在测试 API…");
            apiCheck = NativeAgent.CheckBackend(Language.ActiveCulture.Name == "zh-Hans", apiCheckCancellation.Token, settingsPlayer);
            refreshActivityAt = 0;
        }

        public void CancelApiCheck()
        {
            apiCheckCancellation?.Cancel();
            apiCheckCancellation?.Dispose();
            apiCheckCancellation = null;
            apiCheck = null;
        }

        string SupportInfo()
        {
            var config = BotSettings.For(settingsPlayer);
            string backend = Multiplayer ? "configured on AI client" : config.UseCodex ? "Codex"
                : $"Chat Completions (profile {config.ProfileIndex})";
            string mods = string.Join(", ", ModLoader.Mods.Where(mod => mod.Name != "ModLoader")
                .Select(mod => $"{mod.Name} {mod.Version}"));
            return $"TerraBlind {ModContent.GetInstance<TerraBlind>().Version}\n"
                + $"tModLoader {ModLoader.versionedName}\nMode: {(Multiplayer ? "multiplayer" : "single-player")}\n"
                + $"Agent backend: {backend}\nEnabled mods: {mods}";
        }

        PanelText SummaryLine(int y)
        {
            var line = new PanelText(.76f) { TextColor = Accent, IgnoresMouseInteraction = true };
            Place(line, 2, y, 349, 18);
            body.Append(line);
            return line;
        }

        void Dialog(string title, int height = 105)
        {
            removalTarget = null;
            removalConfirm.RemoveAllChildren();
            removalConfirm.Height.Set(height, 0);
            removalTitle.SetText(title);
            removalConfirm.Append(removalTitle);
            if (removalConfirm.Parent == null)
            {
                if (Open)
                {
                    removalConfirm.HAlign = .5f;
                    removalConfirm.Left.Set(0, 0);
                    removalConfirm.Top.Set(105, 0);
                    body.Append(removalConfirm);
                }
                else
                {
                    removalConfirm.HAlign = 0;
                    removalConfirm.Left.Set(Math.Max(0, roster.GetDimensions().X - 346), 0);
                    removalConfirm.Top.Set(Math.Max(0, GetDimensions().Height - 448), 0);
                    Append(removalConfirm);
                }
            }
        }

        void ShowCharacters()
        {
            List<(string Id, Player Preview)> saved;
            try { saved = HostedWorldStore.Available(); }
            catch (Exception e) { CharacterError(e); return; }
            bool stats = false, gear = false;
            int count = 1;
            void Page(bool swarm)
            {
                int active = HostedBot.Players.Count(HostedBot.IsSwarm);
                int height = swarm ? (active > 0 ? 96 : 60) : saved.Count == 0 ? 25 : Math.Min(saved.Count, 2) * 78 - 4;
                int options = 64 + height;
                Dialog(swarm ? L("Roster.AddHelp") : L("Roster.Characters"), options + 134);
                Button(removalConfirm, swarm ? L("Roster.Create") + $" × {count}" : L("Roster.NewCharacter"),
                    0, options + 54, 150, () => Join(null, swarm, swarm ? count : 1, stats, gear), ActiveSlot);
                Button(removalConfirm, T("Back", "返回"), 158, options + 54, 150, CloseRemoval);
                Button(removalConfirm, L("Roster.Normal"), 0, 25, 150, () => Page(false), swarm ? null : ActiveSlot);
                Button(removalConfirm, "Swarm", 158, 25, 150, () => Page(true), swarm ? ActiveSlot : null);
                void Note(string key, int y, Color color)
                {
                    var line = new PanelText(.74f) { TextColor = color };
                    Place(line, 0, y, 310, 20);
                    line.SetText(L("Roster." + key));
                    line.OnUpdate += _ => line.ShowOverflow(new Vector2(Main.mouseX, Main.mouseY));
                    removalConfirm.Append(line);
                }
                if (swarm)
                {
                    Note("WorldOnly", 60, Color.White);
                    void Adjust(int delta)
                    {
                        count = Math.Clamp(count + delta, 1, Math.Max(1, Main.maxPlayers - 1 - HostedBot.Count));
                        Page(true);
                    }
                    Button(removalConfirm, "-5", 0, 85, 56, () => Adjust(-5));
                    Button(removalConfirm, "-", 62, 85, 48, () => Adjust(-1));
                    var amount = new UIText(count.ToString(), .88f);
                    Place(amount, 116, 89, 76, 22);
                    removalConfirm.Append(amount);
                    Button(removalConfirm, "+", 198, 85, 48, () => Adjust(1));
                    Button(removalConfirm, "+5", 252, 85, 56, () => Adjust(5));
                    if (active > 0)
                        Button(removalConfirm, L("Roster.DismissAll") + $" ({active})", 0, 120, 308, ConfirmSwarmDismissal, new Color(91, 52, 67));
                }
                else if (saved.Count == 0) Note("Portable", 61, Color.White);
                else
                {
                    var list = new UIList { ListPadding = 5, ManualSortMethod = _ => { } };
                    Place(list, 0, 58, 286, height);
                    removalConfirm.Append(list);
                    if (saved.Count > 2)
                    {
                        var scroll = new UIScrollbar();
                        Place(scroll, 293, 58, 15, height);
                        list.SetScrollbar(scroll);
                        removalConfirm.Append(scroll);
                    }
                    foreach (var (id, player) in saved) list.Add(CharacterRow(id, player));
                }
                string Option(string key, bool on) => L("Roster." + key) + " · " + (on ? L("Roster.On") : L("Off"));
                Button(removalConfirm, Option("Stats", stats), 0, options, 150, () => { stats = !stats; Page(swarm); }, stats ? ActiveSlot : null);
                Button(removalConfirm, Option("Gear", gear), 158, options, 150, () => { gear = !gear; Page(swarm); }, gear ? ActiveSlot : null);
                Note(gear ? "Duplicate" : "NewOnly", options + 31, gear ? Color.Gold : Accent);
                bool needsApi = Config.I.AgentEnabled && !Config.I.AgentUseCodex && AgentApiSettings.Read().Issue != AgentApiIssue.None;
                string main = !Config.I.AgentEnabled ? L("Off") : Config.I.AgentUseCodex ? "Codex" : needsApi ? L("SetupNeeded") : "API";
                string decision = DecisionLabel(null, out bool missing);
                var setup = new PanelText(.74f) { TextColor = needsApi || missing ? Color.Gold : Accent };
                Place(setup, 0, options + 88, 308, 20);
                setup.SetText($"{L("Defaults")} · {main} · Decision · {decision}");
                setup.OnUpdate += item => { if (item.IsMouseHovering) Hint(setup.FullText + "\n" + L("SetupHelp") + "\n" + L("DecisionHelp")); };
                removalConfirm.Append(setup);
                removalConfirm.Recalculate();
            }
            Page(false);
        }

        sealed class CharacterPreview : UICharacter
        {
            readonly Player preview;
            public CharacterPreview(Player player) : base(player) => preview = player;

            protected override void DrawSelf(SpriteBatch batch)
            {
                bool previous = preview.socialIgnoreLight;
                try { preview.socialIgnoreLight = true; base.DrawSelf(batch); }
                finally { preview.socialIgnoreLight = previous; }
            }
        }

        UIElement CharacterRow(string id, Player player)
        {
            var row = new UIPanel { BackgroundColor = new Color(35, 48, 82), BorderColor = Frame };
            row.SetPadding(5);
            row.Width.Set(0, 1);
            row.Height.Set(73, 0);
            var avatar = new CharacterPreview(player) { IgnoresMouseInteraction = true, VAlign = .5f };
            row.Append(avatar);
            row.OnMouseOver += (_, _) => { avatar.SetAnimated(true); row.BorderColor = Color.Gold; };
            row.OnMouseOut += (_, _) => { avatar.SetAnimated(false); row.BorderColor = Frame; };
            var name = new PanelText(.87f) { IgnoresMouseInteraction = true };
            Place(name, 66, 2, 147, 21);
            name.SetText(player.name);
            row.Append(name);
            var number = new UIText("#" + id[..6], .65f) { TextColor = Color.LightSteelBlue, IgnoresMouseInteraction = true };
            Place(number, 217, 5, 58, 17);
            row.Append(number);
            void Stat(int x, ReLogic.Content.Asset<Texture2D> texture, int value)
            {
                var icon = new UIImage(texture) { IgnoresMouseInteraction = true };
                Place(icon, x, 31, 22, 22);
                row.Append(icon);
                var label = new UIText(value.ToString(), .82f) { IgnoresMouseInteraction = true };
                Place(label, x + 24, 34, 36, 20);
                row.Append(label);
            }
            Stat(66, TextureAssets.Heart, player.statLifeMax);
            Stat(126, TextureAssets.Mana, player.statManaMax);
            Button(row, L("Roster.AsAI"), 187, 29, 86, () =>
            {
                Dialog(L("Roster.SaveProgress"));
                Button(removalConfirm, L("Roster.JoinAsAI"), 0, 34, 150, () => Join(id), ActiveSlot);
                Button(removalConfirm, T("Cancel", "取消"), 158, 34, 150, ShowCharacters);
                removalConfirm.Recalculate();
            }, ActiveSlot);
            return row;
        }

        void Join(string id, bool swarm = false, int count = 1, bool stats = false, bool gear = false)
        {
            CloseRemoval();
            try
            {
                notice = "";
                for (int i = 0; i < count; i++)
                {
                    var player = NativeAgent.JoinHostedBot(() => id == null ? HostedBot.Spawn(swarm, stats, gear) : HostedBot.LoadCharacter(id));
                    if (player == null)
                    {
                        notice = count > 1 ? T($"Created {i}/{count}. Bot unavailable.", $"已创建 {i}/{count}，Bot 暂不可用。")
                            : T("Bot unavailable.", "Bot 暂不可用。");
                        if (!Open) AgentChat.Display(notice);
                        return;
                    }
                    selected = player.whoAmI;
                }
                Close();
            }
            catch (Exception e) { CharacterError(e); }
        }

        void CharacterError(Exception error)
        {
            CloseRemoval();
            DiagLog.Write("[bot] character operation failed: " + error);
            notice = T("Bot save or load failed. Check the log.", "Bot 存取失败，请查看日志。");
            if (!Open) AgentChat.Display(notice);
        }

        void CloseRemoval()
        {
            if (removalConfirm.Parent != null) removalConfirm.Remove();
            removalConfirm.RemoveAllChildren();
            removalTarget = null;
        }

        void ConfirmRemoval()
        {
            var player = removalTarget;
            CloseRemoval();
            if (player == null) return;
            RemoveBot(player);
        }

        void ConfirmSwarmDismissal()
        {
            var members = HostedBot.Players.Where(HostedBot.IsSwarm).ToArray();
            Dialog(L("Roster.DropAll"));
            Button(removalConfirm, L("Roster.Dismiss") + $" × {members.Length}", 0, 34, 150, () =>
            {
                CloseRemoval();
                foreach (var member in members)
                    if (!RemoveBot(member)) break;
            }, new Color(91, 52, 67));
            Button(removalConfirm, T("Cancel", "取消"), 158, 34, 150, CloseRemoval);
            removalConfirm.Recalculate();
        }

        bool RemoveBot(Player player)
        {
            var target = Recipient(null, player);
            string result;
            try { result = NativeAgent.RemoveHostedBot(player, HostedBot.IsSwarm(player)); }
            catch (Exception e) { CharacterError(e); return false; }
            notice = result switch
            {
                "drops_full" => L("Roster.DropsFull"),
                "busy" => T("Stop the bot's task before removing it.", "请先停止 Bot 的任务。"),
                "removed" => "",
                _ => T("Bot unavailable.", "Bot 已离线。")
            };
            if (result == "removed")
            {
                messages.RemoveAll(message => message.Bot == player.whoAmI);
                drafts.Remove(target);
                if (draftBot == target) { draftBot = null; draft.SetText(""); }
                messageVersion++;
                if (selected == player.whoAmI) selected = HostedBot.Player?.whoAmI ?? -1;
            }
            return result == "removed";
        }

        void Toggle()
        {
            if (Open) { Close(); return; }
            if (!Multiplayer && CurrentHosted == null && compact)
                compact = choseSize = false;
            CloseRemoval();
            Reflow();
            settingsButton.SetText(L("Settings"));
            journalButton.SetText(L("Journal"));
            teleport.SetText(L("Roster.Teleport"));
            sendButton.SetText(L("Roster.Send"));
            Open = true; Append(window); Append(roster); Recalculate();
            if (!choseSize && !Multiplayer && CurrentHosted != null) ToggleCompact();
            shownVersion = -1; refreshActivityAt = 0;
            if (Multiplayer) Refresh();
        }

        public void Unfocus()
        {
            dragOffset = resizeOffset = toggleOffset = null;
            draft?.Unfocus();
            persona?.Unfocus();
            battleEdit?.Unfocus();
            EndRename();
        }

        public void Close()
        {
            CloseRemoval();
            if (!Open) return;
            Unfocus(); CloseSettings(); window.Remove(); Open = false;
        }

        public void ResetDrafts()
        {
            roster.ClearRows();
            drafts.Clear();
            selected = -1;
            draftBot = null;
            draft?.SetText("");
        }

        void ShowDraft(DraftTarget conversation)
        {
            if (draftBot == conversation) return;
            if (draftBot is { } previous) drafts[previous] = draft.Text;
            draftBot = conversation;
            draft.Unfocus();
            draft.SetText(drafts.GetValueOrDefault(conversation, ""));
            refreshActivityAt = 0;
        }

        void Cycle(int direction)
        {
            CloseRemoval();
            var roster = Multiplayer ? bots.Select(bot => bot.Id).ToArray() : HostedBot.Players.Select(bot => bot.whoAmI).ToArray();
            if (roster.Length == 0) return;
            int index = Array.IndexOf(roster, selected);
            selected = roster[(Math.Max(0, index) + direction + roster.Length) % roster.Length];
        }

        void Bind()
        {
            if (!Multiplayer)
            {
                if (CurrentHosted is { } player) NativeAgent.Submit(player, "stop");
                notice = "";
                return;
            }
            var bot = Current;
            if (bot == null || bot.Owner >= 0 && bot.Owner != Main.myPlayer) return;
            if (AgentNetwork.Request(bot.Id, bot.Owner < 0 ? "bind" : "unbind", fromPanel: true))
                notice = T("Waiting for server…", "等待服务器……");
        }

        void ToggleTaskPause()
        {
            if (Multiplayer || removalTarget != null || CurrentHosted is not { } player) return;
            if (!NativeAgent.IdleFollowing(player) && NativeAgent.CanPauseHostedWork(player))
                NativeAgent.PauseHostedWork(player);
            else if (NativeAgent.HasPausedHostedWork(player))
                NativeAgent.Submit(player, "resume");
            else
                NativeAgent.StartHostedExploration(player);
            notice = "";
            refreshActivityAt = 0;
        }

        public bool InsertItem(Item item)
        {
            if (!Open || settingsPage != null || Main.CurrentInputTextTakerOverride != draft) return false;
            var options = new List<string>();
            if (item.prefix > 0) options.Add("p" + item.prefix);
            if (item.stack > 1) options.Add("s" + item.stack);
            string suffix = options.Count == 0 ? "" : "/" + string.Join(",", options);
            string line = draft.Text + $"[i{suffix}:{item.type}]";
            if (line.Length <= DraftField.Limit) draft.SetText(line);
            return true;
        }

        void Send()
        {
            string instruction = draft.Text.Trim();
            if (instruction.Length == 0) return;
            var bot = Multiplayer ? Current : null;
            var hosted = Multiplayer ? null : CurrentHosted;
            if (draftBot != Recipient(bot, hosted))
            {
                notice = T("Bot changed. Draft kept, message not sent.", "Bot 已切换。消息未发送，草稿保留在原对话中。");
                return;
            }
            if (Multiplayer)
            {
                if (bot == null || bot.Owner != Main.myPlayer) { notice = T("Bind a bot first.", "请先绑定 AI。"); return; }
                if (!AgentNetwork.Request(bot.Id, "task " + instruction, fromPanel: true)) return;
                PlayerSpeech(instruction);
            }
            else
            {
                if (!Config.I.AgentEnabled)
                {
                    notice = T("Enable the Agent in mod settings.", "请在模组设置启用 Agent。");
                    return;
                }
                if (hosted == null)
                {
                    notice = T("Add a bot to send it instructions.", "先创建 Bot，再向它发指令。");
                    return;
                }
                AgentChat.SubmitLocal(instruction, hosted);
            }
            notice = "";
            draft.SetText("");
            draft.Unfocus();
        }

        public override void Update(GameTime time)
        {
            var mouse = new Vector2(Main.mouseX, Main.mouseY);
            hoverText = null;
            UpdateGeometry(mouse);
            roster.Layout(this, mouse);
            base.Update(time);
            UpdateRename(mouse);
            if (apiCheck is { IsCompleted: true } checkedApi)
            {
                string result = checkedApi.IsCompletedSuccessfully ? checkedApi.Result
                    : T("Backend check failed. Check the mod settings.", "后端检查失败，请检查模组设置。");
                _ = checkedApi.Exception;
                if (!string.IsNullOrEmpty(result)) notice = result;
                if (settingsPage != null && !journalOpen && copyButton.Parent == null)
                {
                    apiCheckButton.Width.Set((PanelWidth - 31) / 2, 0);
                    settingsPage.Append(copyButton);
                    settingsPage.Recalculate();
                }
                apiCheckCancellation.Dispose();
                apiCheckCancellation = null;
                apiCheck = null;
                refreshActivityAt = 0;
            }
            if (!Open)
            {
                if (toggle.Parent != null) SetToggle(unread ? "AI •" : "AI");
                return;
            }
            unread = false; SetToggle("AI");
            if (settingsPage != null)
            {
                if (!Multiplayer && settingsPlayer != CurrentHosted) CloseSettings();
                else { UpdateSettings(); return; }
            }
            if (Multiplayer && Current == null) selected = bots.FirstOrDefault()?.Id ?? -1;
            var bot = Multiplayer ? Current : null;
            var hosted = Multiplayer ? null : CurrentHosted;
            if (hosted != null) selected = hosted.whoAmI;
            var recipient = Recipient(bot, hosted);
            int conversation = recipient.Slot;
            ShowDraft(recipient);
            headline.SetText(hosted?.name ?? bot?.Name ?? (Multiplayer ? T("Online AI", "在线 AI") : "TerraBlind"));
            var player = hosted;
            healthBar.Ratio = player == null ? 0f : Math.Clamp(player.statLife / (float)Math.Max(1, player.statLifeMax2), 0f, 1f);
            portrait.Target = Multiplayer ? bot == null ? null : Main.player[bot.Id] : hosted;
            healthText.SetText(player != null ? $"{player.statLife} / {player.statLifeMax2} HP" : bot == null ? ""
                : bot.Owner < 0 ? T("Unbound", "未绑定")
                : bot.Owner == Main.myPlayer ? T("Bound to you", "已绑定给你") : T("Bound", "已绑定"));
            SetVisible(portrait, !compact);
            SetVisible(settingsButton, !compact);
            SetVisible(journalButton, !compact && hosted != null);
            SetVisible(healthBar, !compact && player != null);
            SetVisible(healthText, !compact && (player != null || bot != null));
            binding.SetText(Multiplayer ? bot?.Owner == Main.myPlayer ? T("Unbind", "解绑") : T("Bind", "绑定")
                : T("Stop", "停止"));
            SetVisible(refresh, !compact && Multiplayer);
            SetVisible(handle, !InputOnly);
            SetVisible(closeButton, !InputOnly);
            SetVisible(sendButton, !InputOnly);
            SetVisible(status, !InputOnly);
            SetVisible(chatSurface, !InputOnly);
            SetVisible(contextText, !InputOnly && !Multiplayer);
            bool manage = !compact && hosted != null;
            SetVisible(binding, !compact && (Multiplayer || manage));
            SetVisible(add, !compact && !Multiplayer && !HostedBot.InventoryVisible);
            SetVisible(teleport, manage && !HostedBot.Piloting);
            SetVisible(remove, manage);
            if (manage) remove.SetText(L(HostedBot.IsSwarm(hosted) ? "Roster.Dismiss" : "Roster.Leave"));
            UpdateActivity(hosted, bot, time.TotalGameTime.TotalMilliseconds);
            if (compactButton.IsMouseHovering) Hint(L(compact ? "ExpandPanel" : "CompactPanel"));
            if (journalButton.IsMouseHovering) Hint(B("JournalHelp"));
            if (settingsButton.IsMouseHovering) Hint(L("SettingsHelp"));
            if (headline.IsMouseHovering && headline.Text == headline.FullText && botName == null)
                Hint(L(Multiplayer ? "NextPlayer" : hosted == null ? "Move" : "EditName"));
            headline.ShowOverflow(mouse);
            taskText.ShowOverflow(mouse);
            if (decisionText.Parent != null && fullReason.Length > 0 && decisionText.ContainsPoint(mouse))
                Hint(decisionText.FullText + "\n" + fullReason);
            else decisionText.ShowOverflow(mouse);
            if (removalConfirm.Parent != null) removalTitle.ShowOverflow(mouse);
            if (inventoryText.Parent != null && inventoryText.IsMouseHovering && inventoryDetail.Length > 0)
                Hint(inventoryDetail);
            status.ShowOverflow(mouse);
            if (decisionBasis.Parent != null && decisionBasis.IsMouseHovering && fullReason.Length > 0)
                Hint(fullReason);
            if (!InputOnly) UpdateChat(conversation);
        }

        void UpdateChat(int conversation)
        {
            string culture = Language.ActiveCulture.Name;
            bool reset = shownBot != conversation || shownChatCulture != culture;
            if (shownVersion == messageVersion && !reset) return;
            float scroll = chat.ViewPosition;
            bool atBottom = shownBot != conversation || scroll >= chat.GetTotalHeight() - chat.GetInnerDimensions().Height - 8;
            shownVersion = messageVersion; shownBot = conversation;
            shownChatCulture = culture;
            var entries = messages.Where(message => message.Bot == conversation).ToArray();
            var draft = SpeechDraft(conversation);
            if (reset) chat.Clear();
            else
            {
                if (draftRow?.Entry == draft && chat.Count == entries.Length + (draftRow == null ? 0 : 1)
                    && (entries.Length == 0 || ReferenceEquals(chat.Cast<ChatLine>().First().Entry, entries[0]))) return;
                if (draftRow != null) chat.Remove(draftRow);
                var first = entries.FirstOrDefault();
                var expired = chat.Cast<ChatLine>().TakeWhile(row => !ReferenceEquals(row.Entry, first)).ToArray();
                foreach (var row in expired)
                {
                    scroll -= row.GetOuterDimensions().Height + chat.ListPadding;
                    chat.Remove(row);
                }
            }
            chat.AddRange(entries.Skip(chat.Count).Select(entry => new ChatLine(entry, ChatWidth)).ToArray());
            draftRow = draft == null ? null : new ChatLine(draft, ChatWidth);
            if (draftRow != null) chat.Add(draftRow);
            chat.Recalculate();
            chat.ViewPosition = atBottom ? chat.GetTotalHeight() : scroll;
        }

        void UpdateActivity(Player hosted, Bot bot, double now)
        {
            if (now < refreshActivityAt) return;
            refreshActivityAt = now + 100;
            HostedBot.RunAsActor(hosted, () => UpdateActivityForActor(hosted, bot, now));
        }

        void UpdateActivityForActor(Player hosted, Bot bot, double now)
        {
            var context = Multiplayer ? null : NativeAgent.ChatContext(hosted);
            string usage = context?.ContextUsage ?? T("Not reported", "未上报");
            string compression = context?.Compacting == true ? T(" · Compressing…", " · 压缩中…")
                : context?.LastCompactionError != null ? T(" · Compression failed", " · 压缩失败")
                : context?.Compactions > 0 ? T($" · Compressed ×{context.Compactions}", $" · 已压缩 {context.Compactions} 次") : "";
            string contextDetails = T("Context ", "上下文 ") + usage + compression;
            contextText.SetText(compact ? context?.Compacting == true ? "…" : context?.ContextPercent ?? "—" : contextDetails);
            if (contextText.Parent != null && contextText.IsMouseHovering)
            {
                if (context?.TokenUsage?["total"] is { } total && total["inputTokens"] != null && total["outputTokens"] != null)
                    contextDetails += "\n" + L("ThreadTokens") + $" {total["inputTokens"]} / {total["outputTokens"]}";
                if (!Multiplayer) contextDetails += "\n" + DecisionDetails();
                Hint(contextDetails);
            }
            string current = Multiplayer ? bot == null ? "" : statuses.GetValueOrDefault(bot.Id, "")
                : hosted == null ? NativeAgent.Status : NativeAgent.HostedStatus(hosted);
            bool localActor = !Multiplayer;
            var actor = localActor ? hosted ?? Main.LocalPlayer : null;
            bool dead = actor?.dead == true;
            bool activeActor = localActor && !dead && current != "queued" && !current.StartsWith("paused", StringComparison.Ordinal)
                && (current != "idle" || RecedingNav.Active || Dodge.Enabled || FightCoordinator.IsActive);
            string task = activeActor ? AgentTools.Plan.CurrentDescription : null;
            string activity = PlayerStatus(current);
            if (!Multiplayer && (current is "idle" or "failed"))
            {
                var issue = BotSettings.For(hosted).UseCodex ? AgentApiIssue.None : AgentApiSettings.Read(hosted).Issue;
                if (issue != AgentApiIssue.None)
                    activity = AgentApiSettings.Message(issue, Language.ActiveCulture.Name == "zh-Hans");
                else if (current == "idle" && hosted == null)
                    activity = T("Add a bot to get started.", "创建 Bot 后即可开始。");
            }
            string details = "", decision = "", basis = "";
            if (dead)
                activity = RespawnStatus(actor);
            else if (activeActor && ThinkingPause.Frozen)
                activity = T("Game paused for planning", "游戏已暂停，等待规划");
            else if (activeActor && AgentTools.ContactEscapeActive)
                activity = T("Moving away from danger", "正在离开危险地形");
            else if (activeActor && BridgeBuilder.IsRunning)
                activity = T($"Building a bridge · {BridgeBuilder.Placed} placed", $"正在搭桥 · 已放 {BridgeBuilder.Placed} 格");
            else if (activeActor && MineCoordinator.IsActive)
                activity = T("Breaking blocks", "正在挖开方块");
            else if (activeActor && RecedingNav.DisplayGoal is { } destination)
            {
                activity = !RecedingNav.FieldReady ? T("Finding a route", "正在算路")
                    : ThinkingPause.IsStationary ? T("Working through the route", "正在处理眼前的路")
                    : T("Traveling to", "正在前往");
                details = $" ({destination.X}, {destination.Y})";
            }
            else if (activeActor && (Combat.AimTarget.HasValue || FightCoordinator.OwnsUseInput)
                && (hosted ?? Main.LocalPlayer) is { } fighter && !fighter.HeldItem.IsAir)
                activity = T($"Attacking with {fighter.HeldItem.Name}", $"正在用{fighter.HeldItem.Name}攻击");
            else if (activeActor && Dodge.Enabled && Combat.BossOnField())
                activity = T("Fighting a boss", "正在与 Boss 交战");
            else if (hosted != null && AgentTools.Actions.PersistentlyFollowing)
                activity = L("Following");
            else if (activeActor && AgentTools.ControlSession.Tool is string tool)
                activity = PlayerStatus("running " + tool);
            if (activeActor && ThinkingPause.IsStationary && ThinkingPause.StationarySeconds >= 2)
                details += T($" · Still {ThinkingPause.StationarySeconds:0}s", $" · 原地 {ThinkingPause.StationarySeconds:0} 秒");
            if (localActor && !dead && Dodge.Enabled && Dodge.OwnsMovement && Dodge.AppliedDecisionDirection is Dir direction)
            {
                decision = direction == Dir.Stay ? T("Holding position for this attack", "这次攻击先稳住位置")
                    : T("Dodging " + direction.ToString().ToLowerInvariant(), "正在走位 · " + Direction(direction));
                if (JevHud.Enabled) decision += $" · {Dodge.LatencyMs} ms";
                if (Dodge.Snapshot is { } fight)
                {
                    basis = T($"Avoid incoming attacks from {fight.Boss.Name} · {fight.Projectiles.Count} projectiles in view.",
                        $"躲避 {fight.Boss.Name} 的攻击 · 视野内 {fight.Projectiles.Count} 枚弹幕。");
                }
            }
            else if (localActor && !dead && NativeAgent.LatestHostedInstructionDecision(hosted) is { } instruction
                && Stopwatch.GetElapsedTime(instruction.At) < InventoryReceiptDisplay)
            {
                decision = InstructionDecisionText(instruction.Choice);
                basis = Language.GetTextValue("Mods.TerraBlind.AgentPanel.InstructionDecision.Requested", instruction.Message);
            }
            else if (activeActor && AgentScript.IntentStatusFor(hosted) is { } intent)
            {
                if (intent["feedback"] is { } outcome && outcome["by_model"]?.GetValue<bool>() == true
                    && outcome["description"] is { } summary)
                {
                    decision = (outcome["verified"]?.GetValue<bool>() == true
                        ? T("Completed · ", "已完成 · ") : T("Attempted · ", "已尝试 · ")) + summary;
                    basis = AgentTools.LatestDecision is { Channel: "local_intents" } completed
                        && completed.Choice == outcome["id"]?.ToString() ? T(completed.Basis, completed.BasisZh) : "";
                }
                if (intent["status"]?.ToString() == "executing" && intent["current_by_model"]?.GetValue<bool>() == true
                    && intent["current"]?["description"] is { } description)
                {
                    decision = T("Executing · ", "正在执行 · ") + description;
                    basis = AgentTools.LatestDecision is { Channel: "local_intents" } executing
                        && executing.Choice == intent["current"]?["id"]?.ToString() ? T(executing.Basis, executing.BasisZh) : "";
                }
            }
            var latest = localActor ? AgentTools.LatestDecision : null;
            if (decision.Length == 0 && activeActor && latest is { } report
                && Stopwatch.GetElapsedTime(report.At) < InventoryReceiptDisplay)
            {
                string label = report.Outcome switch
                {
                    "applied" => T("Script applied", "脚本已执行"),
                    "rejected" => T("Action rejected", "动作被拒绝"),
                    _ => T("Decision chose", "Decision 选择")
                };
                decision = label + " · " + T(report.Description, report.DescriptionZh ?? report.Description);
                basis = T(report.Basis, report.BasisZh);
            }
            if (activity != lastActivity || decision != lastDecision)
            {
                highlightUntil = now + 1500;
                lastActivity = activity;
                lastDecision = decision;
            }
            taskText.SetText(task == null ? "" : T("Task · ", "任务 · ") + task);
            fullActivity = notice.Length != 0 ? notice : !dead && NativeAgent.Protecting(hosted)
                ? T("Covering you · loot paused", "优先保护，暂停拾取") : activity + details;
            status.SetText(fullActivity);
            status.TextColor = now < highlightUntil ? new Color(155, 238, 212) : Accent;
            decisionText.SetText(decision);
            decisionText.TextColor = new Color(235, 207, 136);
            string reason = string.IsNullOrWhiteSpace(basis) ? "" : Language.GetTextValue("Mods.TerraBlind.AgentPanel.Why", basis);
            if (reason != fullReason)
            {
                fullReason = reason;
                var preview = Wrap(fullReason, PanelWidth - 36, .73f).Take(3).ToArray();
                if (preview.Length == 3) preview[1] = FitLine(preview[1] + "…", PanelWidth - 36, .73f);
                decisionBasis.SetText(string.Join("\n", preview.Take(2)));
            }
            string inventorySummary = "";
            inventoryDetail = "";
            if (localActor && NativeAgent.LatestParallelReceipt is { Receipt: { } inventory, At: var at }
                && inventory["worker"]?.ToString().StartsWith("inventory:", StringComparison.Ordinal) == true
                && Stopwatch.GetElapsedTime(at) < InventoryReceiptDisplay)
                (inventorySummary, inventoryDetail) = InventoryDecision(inventory);
            if (activeActor && Config.I.AgentDecisionEnabled && inventorySummary.Length == 0)
                inventorySummary = NativeAgent.InventoryDecisionIssue switch
                {
                    "decision_not_configured" => T("Set up Decision for automatic management", "自动管理需配置 Decision"),
                    "decision_unavailable" => T("Automatic management waiting for Decision", "自动管理等待 Decision 恢复"),
                    _ => ""
                };
            inventoryText.SetText(inventorySummary.Length == 0 ? "" : T("Inventory · ", "背包 · ") + inventorySummary);
            bool canPause = hosted != null && !NativeAgent.IdleFollowing(hosted) && NativeAgent.CanPauseHostedWork(hosted);
            bool canResume = hosted != null && NativeAgent.HasPausedHostedWork(hosted);
            bool showTaskControl = canPause || canResume || (hosted != null && NativeAgent.CanStartHostedExploration(hosted));
            SetVisible(pauseResume, showTaskControl && !InputOnly);
            if (showTaskControl)
                pauseResume.SetText(canPause ? T("Pause", "暂停") : canResume ? T("Resume", "继续") : T("Explore", "自由发育"));
            LayoutSummary(task != null, decision.Length != 0, fullReason.Length > 0, inventorySummary.Length > 0, showTaskControl);
        }

        static string InstructionDecisionText(string choice)
        {
            const string key = "Mods.TerraBlind.AgentPanel.InstructionDecision.";
            const string travel = "replace_with_travel_to_";
            if (choice.StartsWith(travel, StringComparison.Ordinal))
                return Language.GetTextValue(key + "Travel", Language.GetTextValue(key + "Biomes." + choice[travel.Length..]));
            string action = choice switch
            {
                "replace_with_quick_heal" => "Heal",
                "replace_with_quick_mana" => "Mana",
                "replace_with_approach_player" => "Approach",
                "replace_with_follow_player" => "Follow",
                _ => "Replace"
            };
            return Language.GetTextValue(key + action);
        }

        void LayoutSummary(bool hasTask, bool hasDecision, bool hasBasis, bool hasInventory, bool hasPauseControl)
        {
            if (compact) hasTask = hasDecision = hasBasis = hasInventory = false;
            var layout = (hasTask, hasDecision, hasBasis, hasInventory, hasPauseControl);
            if (summaryLayout == layout) return;
            summaryLayout = layout;
            SetVisible(taskText, hasTask);
            SetVisible(decisionText, hasDecision);
            SetVisible(decisionBasis, hasBasis);
            SetVisible(inventoryText, hasInventory);
            if (InputOnly) return;
            int y = compact ? 34 : SummaryTop + (hasTask ? 21 : 0);
            status.Top.Set(y, 0);
            status.Width.Set(PanelWidth - (hasPauseControl ? 123 : 29), 0);
            pauseResume.Top.Set(y - 1, 0);
            y += 21;
            decisionText.Top.Set(y, 0);
            if (hasDecision) y += 21;
            decisionBasis.Top.Set(y, 0);
            if (hasBasis) y += 38;
            inventoryText.Top.Set(y, 0);
            if (hasInventory) y += 21;
            int top = y + 8;
            float scroll = chat.ViewPosition;
            bool atBottom = scroll >= chat.GetTotalHeight() - chat.GetInnerDimensions().Height - 8;
            chatSurface.Top.Set(top, 0);
            chatSurface.Height.Set(ChatBottom - top, 0);
            chat.Height.Set(ChatBottom - top - 16, 0);
            chatScrollbar.Height.Set(ChatBottom - top - 16, 0);
            window.Recalculate();
            chat.ViewPosition = atBottom ? chat.GetTotalHeight() : scroll;
        }

        static (string, string) InventoryDecision(JsonObject receipt)
        {
            if (receipt["equipped_grapple"] is { } grapple)
                return (T($"Equipped {grapple}", $"装备了{grapple}"),
                    T("The grapple slot was empty. A latched hook also resists knockback.",
                        "钩爪栏原来是空的。勾住以后还能防击退。"));
            if (receipt["equipped"] is { } equipped)
            {
                string equipmentBasis = receipt["replaced"] is { } old
                    ? T($"Replaced {old} after comparing the loadout.", $"比较装备后换下 {old}。")
                    : T("Filled an empty equipment slot.", "利用空着的装备栏。");
                if (receipt["defense_change"]?.GetValue<int>() is > 0 and var defense)
                    equipmentBasis += T($" +{defense} base defense.", $" 基础防御 +{defense}。");
                return (T($"Equipped {equipped}", $"已装备 {equipped}"),
                    equipmentBasis);
            }
            if (receipt["potion_type"]?.GetValue<int>() is int type && receipt["outcome"]?.ToString() == "used")
            {
                string potion = Lang.GetItemNameValue(type);
                return (T($"Used {potion}", $"已使用 {potion}"),
                    receipt["buff"] is { } buff ? T($"Applied {buff} for the current activity.", $"当前行动用到 {buff}，已生效。")
                        : T("Selected to restore health or mana.", "用于补充生命或魔力。"));
            }
            if (receipt["stored"] != null)
                return (T("Quick-stacked into personal storage", "已快速堆叠进个人储物"),
                    T("Keep items recoverable and free inventory space.", "保留物品，腾出背包空间。"));
            if (receipt["trashed"] is JsonArray trashed)
                return (T("Discarded ", "已丢弃 ") + string.Join(", ", trashed.Select(item => item["name"]?.ToString())),
                    T($"Free slots: {receipt["previous_free_slots"]}. Decision marked these items expendable.",
                        $"原本剩 {receipt["previous_free_slots"]} 个空格，Decision 判定这些物品可舍弃。"));
            return ("", "");
        }

        void SetToggle(string label)
        {
            if (compactLabel == label) return;
            compactLabel = label;
            toggle.SetText(label);
            toggle.Recalculate();
        }

        internal static string PlayerStatus(string status) => status switch
        {
            "waiting for decision" or "waiting for model" or "queued" => T("Planning the next step", "正在安排下一步"),
            "waiting for answer" => T("Waiting for your reply", "等待你的回复"),
            "running nav_to" => T("Traveling", "正在赶路"),
            "running gather" => T("Collecting resources", "正在采集"),
            "running mine" => T("Mining", "正在挖掘"),
            "running place_at" => T("Placing blocks", "正在放置"),
            "running build_bridge" => T("Building a bridge", "正在搭桥"),
            "running build_house" => T("Building a house", "正在建房"),
            "running craft_recipe" or "running craft_into_inventory" => T("Crafting an item", "正在制作物品"),
            "running collect_treasure" or "running loot_all" => T("Collecting loot", "正在拿战利品"),
            "running use_item" => T("Using an item", "正在使用物品"),
            "running fight" => T("Fighting nearby enemies", "正在打附近的怪"),
            "running act" or "running run_script" or "background action running" => T("Carrying out the plan", "正在执行计划"),
            "continuing locally" => T("Continuing the current action", "正在继续当前动作"),
            "idle" or "" => T("Ready", "待命"),
            "failed" => T("Task stopped", "任务停止"),
            _ when status.StartsWith("paused", StringComparison.Ordinal) => T("Task paused", "任务已暂停"),
            _ when status.StartsWith("running ", StringComparison.Ordinal) => T("Working on the task", "正在执行任务"),
            _ => status
        };

        static string Direction(Dir direction) => direction switch
        {
            Dir.Up => "上", Dir.UpRight => "右上", Dir.Right => "右", Dir.DownRight => "右下",
            Dir.Down => "下", Dir.DownLeft => "左下", Dir.Left => "左", Dir.UpLeft => "左上", _ => ""
        };

        void SetVisible(UIElement item, bool visible)
        {
            if (visible && item.Parent == null)
            {
                body.Append(item);
                if (removalConfirm?.Parent == body) body.Append(removalConfirm);
            }
            else if (!visible && item.Parent != null) item.Remove();
        }
    }

    sealed class HealthBar : UIElement
    {
        public float Ratio;

        protected override void DrawSelf(SpriteBatch batch)
        {
            var box = GetDimensions().ToRectangle();
            batch.Draw(TextureAssets.MagicPixel.Value, box, new Color(53, 66, 89));
            box.Inflate(-1, -1);
            batch.Draw(TextureAssets.MagicPixel.Value, box, new Color(19, 26, 43));
            box.Width = (int)(box.Width * Ratio);
            if (box.Width > 0)
                batch.Draw(TextureAssets.MagicPixel.Value, box, Color.Lerp(new Color(210, 89, 103), new Color(93, 191, 142), Ratio));
        }
    }

    internal static string DescribeItemLinks(string text)
    {
        if (!text.Contains("[i", StringComparison.Ordinal)) return text;
        return ChatManager.Regexes.Format.Replace(text, match =>
            match.Groups["tag"].Value is "i" or "item" && int.TryParse(match.Groups["text"].Value, out int type)
                && type > 0 && type < ItemLoader.ItemCount ? $"{match.Value} ({Lang.GetItemNameValue(type)})" : match.Value);
    }

    sealed class ItemText
    {
        public const char Icon = '\uFFFC';
        const int IconWidth = 24;
        readonly List<TextSnippet> items = new();
        public string Text { get; private set; }

        public static ItemText Parse(string text)
        {
            if (!text.Contains("[i", StringComparison.OrdinalIgnoreCase)) return null;
            var result = new ItemText();
            ITagHandler handler = new Terraria.GameContent.UI.Chat.ItemTagHandler();
            result.Text = ChatManager.Regexes.Format.Replace(text.Replace(Icon, ' '), match =>
            {
                string tag = match.Groups["tag"].Value, id = match.Groups["text"].Value;
                string options = match.Groups["options"].Value;
                if (tag is not ("i" or "item") || !int.TryParse(id, out int type) || type <= 0 || type >= ItemLoader.ItemCount)
                    return match.Value;
                // Model text must never pass serialized mod data to ItemIO.
                foreach (string option in options.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (option[0] is not ('s' or 'x' or 'p') || !int.TryParse(option.AsSpan(1), out int n) || n < 0
                        || option[0] == 'p' && n >= PrefixLoader.PrefixCount) return match.Value;
                result.items.Add(handler.Parse(id, Color.White, options));
                return Icon.ToString();
            });
            return result.items.Count == 0 ? null : result;
        }

        public static float Measure(string line) => line.Split(Icon).Sum(part =>
            FontAssets.MouseText.Value.MeasureString(part).X + IconWidth) - IconWidth;

        public void Draw(SpriteBatch batch, string text, Vector2 at, Color color, float scale, int? firstItem = null)
        {
            int i = firstItem ?? items.Count - text.Count(c => c == Icon);
            var font = FontAssets.MouseText.Value;
            var mouse = new Point(Main.mouseX, Main.mouseY);
            foreach (string line in text.Split('\n'))
            {
                Vector2 pos = at;
                var parts = line.Split(Icon);
                for (int j = 0; j < parts.Length; j++)
                {
                    if (j > 0)
                    {
                        var item = items[i++];
                        item.UniqueDraw(false, out var size, batch, pos, Color.White * (color.A / 255f), scale);
                        if (firstItem == null && batch.GraphicsDevice.ScissorRectangle.Contains((new Vector2(mouse.X,mouse.Y) * Main.UIScale).ToPoint())
                            && new Rectangle((int)pos.X, (int)pos.Y, (int)size.X, (int)size.Y).Contains(mouse))
                            item.OnHover();
                        pos.X += size.X;
                    }
                    if (parts[j].Length == 0) continue;
                    Utils.DrawBorderString(batch, parts[j], pos, color, scale);
                    pos.X += font.MeasureString(parts[j]).X * scale;
                }
                at.Y += font.LineSpacing * scale;
            }
        }
    }

    sealed class DraftField(Action send, string placeholder = null) : PanelState.CenteredButton("", .83f)
    {
        public const int Limit = 3900;
        ItemText links;
        static readonly Color Field = new(11, 19, 33);
        static readonly Color FieldBorder = new(62, 82, 118);
        static readonly Color FocusBorder = new(112, 191, 170);
        bool focused;
        string draft = "";
        string measuredDraft, visibleDraft;
        float measuredWidth;
        object measuredFont;
        public new string Text => draft;
        public override void LeftMouseDown(UIMouseEvent evt)
        {
            base.LeftMouseDown(evt);
            FocusInput();
        }
        public void FocusInput()
        {
            if (focused) return;
            if (Main.drawingPlayerChat) Main.ClosePlayerChat();
            Main.clrInput();
            focused = true;
            Main.CurrentInputTextTakerOverride = this;
            PlayerInput.WritingText = true;
        }
        public void Unfocus()
        {
            focused = false;
            if (!ReferenceEquals(Main.CurrentInputTextTakerOverride, this)) return;
            Main.CurrentInputTextTakerOverride = null;
            PlayerInput.WritingText = false;
        }
        public new void SetText(string value)
        {
            if (value.Length > Limit)
            {
                int[] starts = StringInfo.ParseCombiningCharacters(value);
                int index = Array.BinarySearch(starts, Limit);
                value = value[..starts[index >= 0 ? index : ~index - 1]];
            }
            draft = value;
        }

        string VisibleText()
        {
            if (draft.Length == 0) return placeholder ?? T("Message…", "发消息……");
            var font = FontAssets.MouseText.Value;
            float width = Math.Max(0, GetInnerDimensions().Width - 6);
            if (measuredDraft == draft && measuredWidth == width && measuredFont == font) return visibleDraft;
            measuredDraft = draft;
            measuredWidth = width;
            measuredFont = font;
            string line = draft.Replace('\r', ' ').Replace('\n', ' ');
            links = placeholder == null ? ItemText.Parse(line) : null;
            line = links?.Text ?? line;
            float Measure(string value) => (links == null ? font.MeasureString(value).X : ItemText.Measure(value)) * .83f;
            if (Measure(line) <= width) return visibleDraft = line;
            int[] starts = StringInfo.ParseCombiningCharacters(line);
            int low = 1, high = starts.Length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (Measure("…" + line[starts[mid]..]) <= width) high = mid;
                else low = mid + 1;
            }
            return visibleDraft = low < starts.Length ? "…" + line[starts[low]..] : "";
        }

        public override void Update(GameTime time)
        {
            if (Main.mouseLeft && !ContainsPoint(new Vector2(Main.mouseX, Main.mouseY))
                && !(placeholder == null && Main.playerInventory && Linking)) Unfocus();
            if (focused)
            {
                PlayerInput.WritingText = true;
                Main.CurrentInputTextTakerOverride = this;
            }
            base.Update(time);
        }

        protected override void DrawSelf(SpriteBatch batch)
        {
            if (focused && !Main.drawingPlayerChat && Main.hasFocus)
            {
                Main.CurrentInputTextTakerOverride = this;
                PlayerInput.WritingText = true;
                Main.instance.HandleIME();
                SetText(Main.GetInputText(draft));
                if (Main.inputTextEscape) { Main.inputTextEscape = false; Unfocus(); }
                else if (Main.inputTextEnter) { Main.inputTextEnter = false; send(); }
            }
            BackgroundColor = Field;
            BorderColor = focused ? FocusBorder : FieldBorder;
            TextColor = draft.Length == 0 ? new Color(155, 177, 203) : Color.White;
            string display = VisibleText();
            bool rich = draft.Length > 0 && links != null;
            string label = rich ? "" : display;
            if (base.Text != label) base.SetText(label);
            base.DrawSelf(batch);
            if (rich) links.Draw(batch, display, GetDimensions().Center() - new Vector2(ItemText.Measure(display) * .415f, 10), TextColor, .83f);
        }
    }
}
