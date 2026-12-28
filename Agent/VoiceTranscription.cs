using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDL2;

namespace TerraBlind;

internal sealed class VoiceCapture : IDisposable
{
    internal const string Disabled = ":off:";
    internal const int Rate = 16000;
    internal const int MaxBytes = Rate * 2 * 30;
    uint device;

    internal static List<string> Devices()
    {
        var devices = new List<string>();
        if (SDL.SDL_InitSubSystem(SDL.SDL_INIT_AUDIO) != 0) return devices;
        try
        {
            int count = SDL.SDL_GetNumAudioDevices(1);
            for (int i = 0; i < count; i++)
            {
                var name = SDL.SDL_GetAudioDeviceName(i, 1);
                if (!string.IsNullOrEmpty(name) && !devices.Contains(name)) devices.Add(name);
            }
        }
        finally { SDL.SDL_QuitSubSystem(SDL.SDL_INIT_AUDIO); }
        return devices;
    }

    internal bool Open(string name)
    {
        if (SDL.SDL_InitSubSystem(SDL.SDL_INIT_AUDIO) != 0) return false;
        var spec = new SDL.SDL_AudioSpec { freq = Rate, format = SDL.AUDIO_S16LSB, channels = 1, samples = 512 };
        device = string.IsNullOrEmpty(name)
            ? SDL.SDL_OpenAudioDevice(IntPtr.Zero, 1, ref spec, out _, 0)
            : SDL.SDL_OpenAudioDevice(name, 1, ref spec, out _, 0);
        if (device == 0)
        {
            SDL.SDL_QuitSubSystem(SDL.SDL_INIT_AUDIO);
            return false;
        }
        SDL.SDL_PauseAudioDevice(device, 0);
        return true;
    }

    internal byte[] Finish()
    {
        SDL.SDL_PauseAudioDevice(device, 1);
        uint size = SDL.SDL_GetQueuedAudioSize(device);
        if (size == 0 || size > MaxBytes) return [];
        var pcm = new byte[size];
        var handle = GCHandle.Alloc(pcm, GCHandleType.Pinned);
        try
        {
            return SDL.SDL_DequeueAudio(device, handle.AddrOfPinnedObject(), size) == size ? pcm : [];
        }
        finally { handle.Free(); }
    }

    public void Dispose()
    {
        if (device == 0) return;
        SDL.SDL_CloseAudioDevice(device);
        SDL.SDL_QuitSubSystem(SDL.SDL_INIT_AUDIO);
        device = 0;
    }
}

internal static class VoiceTranscription
{
    internal static bool HasAudio(byte[] pcm)
    {
        if (pcm.Length < VoiceCapture.Rate / 2 || pcm.Length > VoiceCapture.MaxBytes || pcm.Length % 2 != 0) return false;
        int audible = 0;
        for (int i = 0; i < pcm.Length; i += 2)
            if (Math.Abs((int)BitConverter.ToInt16(pcm, i)) > 180 && ++audible >= 160) return true;
        return false;
    }

    static byte[] Wave(byte[] pcm)
    {
        using var stream = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(VoiceCapture.Rate);
        writer.Write(VoiceCapture.Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        return stream.GetBuffer();
    }

    internal static async Task<string> Send(HttpClient client, string key, byte[] pcm, string names, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var form = new MultipartFormDataContent();
        request.Content = form;
        form.Add(new StringContent("gpt-transcribe"), "model");
        form.Add(new StringContent("Terraria gameplay. Commands and conversation about digging, crafting and fighting. Teammates: " + names), "prompt");
        var audio = new ByteArrayContent(Wave(pcm));
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "voice.wav");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return result.RootElement.GetProperty("text").GetString()?.Trim() ?? "";
    }
}
