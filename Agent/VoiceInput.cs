using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed partial class AgentPanel
{
    sealed record VoiceTarget(Player Player, string Name, int Slot);
    ModKeybind talk;
    VoiceCapture capture;
    VoiceTarget[] audience;
    Player preferred;
    long started, showUntil;
    string voiceStatus;
    string voiceKey;
    HttpClient voiceClient;
    CancellationTokenSource voiceTimeout;
    Task<string> transcript;
    Task<int[]> recipients;
    int sent;

    static string VoiceText(string key) => Language.GetTextValue("Mods.TerraBlind.AgentPanel.Voice." + key);
    string AudienceName => audience.Length == 1 ? audience[0].Name : VoiceText("Group");

    static string TranscriptionKey()
    {
        if (!string.IsNullOrWhiteSpace(DecisionBackend.OpenAiKey)) return DecisionBackend.OpenAiKey;
        var api = AgentApiSettings.Read();
        return Uri.TryCreate(api.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.Host == "api.openai.com" ? api.Key : null;
    }

    VoiceTarget[] VoiceAudience()
    {
        if (Multiplayer)
        {
            var bound = bots.Where(b => b.Owner == Main.myPlayer && Main.player[b.Id].active
                && Main.player[b.Id].name == b.Name).ToArray();
            if (state.Open) bound = bound.Where(b => b.Id == state.VoiceSlot).ToArray();
            return bound.Select(b => new VoiceTarget(Main.player[b.Id], b.Name, b.Id)).ToArray();
        }
        return HostedBot.Players.Where(p => p.active && (!state.Open || p == state.SelectedBot))
            .Select(p => new VoiceTarget(p, p.name, p.whoAmI)).ToArray();
    }

    void UpdateVoice()
    {
        if (talk == null || Main.gameMenu || (capture == null && transcript == null && !talk.JustPressed)) return;
        if (Config.I.VoiceMicrophone == VoiceCapture.Disabled || !Visible || Main.hideUI || !Main.hasFocus || HostedBot.Piloting || Main.drawingPlayerChat ||
            Main.editSign || Main.editChest || PlayerInput.WritingText || Main.CurrentInputTextTakerOverride != null ||
            Main.keyState.IsKeyDown(Keys.Escape) || !Multiplayer && !Config.I.AgentEnabled)
        {
            CancelVoice();
            return;
        }
        if (transcript != null)
        {
            if (transcript.IsCompleted) DeliverVoice();
            return;
        }
        try
        {
            if (capture == null)
            {
                audience = VoiceAudience();
                if (audience.Length == 0) { CancelVoice("Select"); return; }
                voiceKey = TranscriptionKey();
                if (string.IsNullOrWhiteSpace(voiceKey)) { CancelVoice("Key"); return; }
                preferred = Multiplayer ? audience.FirstOrDefault(t => t.Slot == state.VoiceSlot)?.Player
                    ?? audience[0].Player : ChatRecipient;
                started = Environment.TickCount64;
                capture = new VoiceCapture();
                if (!capture.Open(Config.I.VoiceMicrophone)) CancelVoice("Mic");
                return;
            }
            if (Environment.TickCount64 - started >= 30000) { CancelVoice("Limit"); return; }
            if (talk.Current) return;
            byte[] pcm = capture.Finish();
            capture.Dispose();
            capture = null;
            if (!VoiceTranscription.HasAudio(pcm)) { CancelVoice("Silent"); return; }
            voiceClient ??= new HttpClient();
            voiceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var names = string.Join(", ", audience.Take(16).Select(t => t.Name));
            transcript = VoiceTranscription.Send(voiceClient, voiceKey, pcm, names, voiceTimeout.Token);
        }
        catch (Exception e)
        {
            DiagLog.Write("[voice] capture: " + e.GetType().Name);
            CancelVoice("Mic");
        }
    }

    void DeliverVoice()
    {
        if (!transcript.IsCompletedSuccessfully)
        {
            var error = transcript.Exception?.GetBaseException();
            var code = (error as HttpRequestException)?.StatusCode;
            DiagLog.Write($"[voice] transcription: {error?.GetType().Name ?? "timeout"} {code}");
            CancelVoice("Failed");
            return;
        }
        var text = transcript.Result;
        if (text.Length == 0 || text.Length > DraftField.Limit) { CancelVoice("Silent"); return; }
        foreach (var t in audience)
        {
            if (!t.Player.active || t.Player.name != t.Name || Main.player[t.Slot] != t.Player ||
                (Multiplayer ? !bots.Any(b => b.Id == t.Slot && b.Owner == Main.myPlayer && b.Name == t.Name)
                             : HostedBot.GetPlayer(t.Slot) != t.Player))
            { CancelVoice("Changed"); return; }
        }
        if (Multiplayer)
        {
            if (audience.Length == 1)
                recipients ??= Task.FromResult(new[] { audience[0].Slot });
            else if (recipients == null)
            {
                voiceTimeout.CancelAfter(TimeSpan.FromSeconds(4));
                recipients = AgentChat.RouteGroup(audience.Select(t => t.Player).ToArray(), preferred, text, voiceTimeout.Token);
            }
            if (!recipients.IsCompleted) return;
            if (!recipients.IsCompletedSuccessfully || recipients.Result.Length == 0) { CancelVoice("NoMatch"); return; }
            int slot = recipients.Result[sent];
            if (!AgentNetwork.Request(slot, "task " + text, fromPanel: true))
            {
                if (voiceTimeout.IsCancellationRequested) CancelVoice("Busy");
                return;
            }
            if (sent++ == 0) PlayerSpeech(text);
            if (sent < recipients.Result.Length) return;
        }
        else if (audience.Length == 1)
            AgentChat.SubmitLocal(text, audience[0].Player);
        else
        {
            if (HostedBot.Players.Count(p => p.active) != audience.Length) { CancelVoice("Changed"); return; }
            AgentChat.Display($"<{Main.LocalPlayer.name}> {text}", 120, 200, 255);
            PlayerSpeech(text);
            AgentChat.SubmitGroup(text, preferred);
        }
        CancelVoice();
    }

    void CancelVoice(string error = null)
    {
        capture?.Dispose();
        capture = null;
        voiceTimeout?.Cancel();
        voiceTimeout?.Dispose();
        voiceTimeout = null;
        transcript = null;
        voiceKey = null;
        recipients = null;
        sent = 0;
        audience = null;
        preferred = null;
        voiceStatus = error == null ? null : VoiceText(error);
        showUntil = Environment.TickCount64 + 3000;
    }

    void DrawVoice(SpriteBatch batch)
    {
        bool recording = capture != null;
        string text = recording ? $"{VoiceText("Recording")}   {AudienceName}   {(Environment.TickCount64 - started) / 1000}s"
            : transcript != null ? $"{VoiceText(recipients == null ? "Transcribing" : "Sending")}   {AudienceName}"
            : Environment.TickCount64 < showUntil ? voiceStatus : null;
        if (text == null) return;
        var screen = PlayerInput.OriginalScreenSize / Main.UIScale;
        var size = FontAssets.MouseText.Value.MeasureString(text);
        float scale = Math.Min(.86f, (screen.X - 50) / Math.Max(1, size.X));
        int width = (int)(size.X * scale) + 36;
        var box = new Rectangle((int)(screen.X - width) / 2, (int)screen.Y - 100, width, 38);
        var color = recording ? new Color(112, 230, 188) : new Color(255, 214, 130);
        DrawBubble(batch, box, new Point(box.Center.X, box.Y - 8), color * .7f, .96f);
        Utils.DrawBorderString(batch, text, new Vector2(box.Center.X, box.Y + 8), Color.White, scale, .5f);
    }
}
