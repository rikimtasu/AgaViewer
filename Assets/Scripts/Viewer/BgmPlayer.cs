using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AgaViewer.Core;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Decodes and plays Alice Gear Aegis's native CRIWARE HCA BGM tracks (bgm*.cpk -> AFS2/AWB)
    /// using vgmstream-cli.exe on a background thread with zero permanent file duplication and
    /// exact sample-accurate native loop points (loopStart -> loopEnd).
    /// </summary>
    public sealed class BgmPlayer : MonoBehaviour
    {
        private sealed class DecodedTrack
        {
            public float[] Samples;
            public int Channels;
            public int SampleRate;
            public int LoopStartSample;
            public int LoopEndSample;
            public string Error;
        }

        private static readonly Regex LoopStartRegex = new Regex(@"loop start:\s*(\d+)\s*samples", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LoopEndRegex = new Regex(@"loop end:\s*(\d+)\s*samples", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private AudioSource _source;
        private AudioClip _activeClip;
        private int _loopStartSample;
        private int _loopEndSample;
        private bool _hasLoopPoints;
        private int _loadGeneration;
        private string _assetDir;
        private int _clipTrackIndex = -1;

        public IReadOnlyList<IndexedBgmTrack> Tracks { get; private set; } = Array.Empty<IndexedBgmTrack>();
        public int CurrentIndex { get; private set; } = -1;
        public IndexedBgmTrack CurrentTrack => (CurrentIndex >= 0 && CurrentIndex < Tracks.Count) ? Tracks[CurrentIndex] : null;
        public bool IsPlaying => _source != null && _source.isPlaying;
        public bool IsLoading { get; private set; }
        public string StatusMessage { get; private set; } = string.Empty;

        private float _volume = 0.35f;
        private bool _muted;

        public float Volume
        {
            get => _volume;
            set
            {
                _volume = Mathf.Clamp01(value);
                SyncAudioSettings();
            }
        }

        public bool Muted
        {
            get => _muted;
            set
            {
                _muted = value;
                SyncAudioSettings();
            }
        }

        private void Awake()
        {
            EnsureAudioSource();
        }

        private void EnsureAudioSource()
        {
            if (_source == null)
            {
                _source = GetComponent<AudioSource>();
                if (_source == null)
                    _source = gameObject.AddComponent<AudioSource>();
                _source.playOnAwake = false;
                _source.loop = true;
                _source.spatialBlend = 0f;
            }
            SyncAudioSettings();
        }

        private void SyncAudioSettings()
        {
            if (_source != null)
            {
                _source.volume = _muted ? 0f : _volume;
                _source.mute = _muted;
            }
        }

        public void Initialize(string assetDir, IReadOnlyList<IndexedBgmTrack> tracks, bool autoPlayHomeBgm = false)
        {
            _assetDir = assetDir;
            Tracks = tracks ?? Array.Empty<IndexedBgmTrack>();
            EnsureAudioSource();

            if (Tracks.Count > 0)
            {
                // Pre-select official Home BGM ("bgm01" = ♪ Green Office) so one click on Play starts it immediately
                int homeIdx = FindTrackIndexById("bgm01");
                if (homeIdx < 0) homeIdx = 0;
                CurrentIndex = homeIdx;
                if (autoPlayHomeBgm)
                    PlayIndex(homeIdx);
            }
        }

        public int FindTrackIndexById(string bgmId)
        {
            if (string.IsNullOrEmpty(bgmId) || Tracks == null) return -1;
            for (int i = 0; i < Tracks.Count; i++)
            {
                if (string.Equals(Tracks[i].bgmId, bgmId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Tracks[i].fileName, bgmId, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        public void PlayById(string bgmId)
        {
            int idx = FindTrackIndexById(bgmId);
            if (idx >= 0) PlayIndex(idx);
        }

        public void SelectTrackWithoutPlaying(int index)
        {
            if (Tracks == null || index < 0 || index >= Tracks.Count) return;
            CurrentIndex = index;
        }

        public void PlayIndex(int index)
        {
            if (Tracks == null || index < 0 || index >= Tracks.Count) return;
            CurrentIndex = index;
            StartCoroutine(LoadAndPlayRoutine(Tracks[index], index, ++_loadGeneration));
        }

        public void NextTrack()
        {
            if (Tracks == null || Tracks.Count == 0) return;
            PlayIndex((CurrentIndex + 1) % Tracks.Count);
        }

        public void PrevTrack()
        {
            if (Tracks == null || Tracks.Count == 0) return;
            PlayIndex((CurrentIndex - 1 + Tracks.Count) % Tracks.Count);
        }

        public void TogglePlayPause()
        {
            if (_source == null) return;
            if (_source.isPlaying)
                _source.Pause();
            else if (_activeClip != null)
                _source.UnPause();
            else if (CurrentIndex >= 0)
                PlayIndex(CurrentIndex);
            else if (Tracks.Count > 0)
                PlayIndex(0);
        }

        public void Stop()
        {
            _loadGeneration++;
            IsLoading = false;
            if (_source != null)
            {
                _source.Stop();
                _source.clip = null;
            }
            if (_activeClip != null)
            {
                Destroy(_activeClip);
                _activeClip = null;
            }
            _hasLoopPoints = false;
            _clipTrackIndex = -1;
            StatusMessage = "BGM stopped";
        }

        private IEnumerator LoadAndPlayRoutine(IndexedBgmTrack track, int index, int gen)
        {
            EnsureAudioSource();
            IsLoading = true;
            StatusMessage = $"Loading BGM: {track.displayName}...";

            string cpkPath = Path.IsPathRooted(track.cpkFile)
                ? track.cpkFile
                : Path.Combine(_assetDir ?? string.Empty, track.cpkFile);
            string vgmExe = Path.Combine(Application.streamingAssetsPath, "vgmstream", "vgmstream-cli.exe");

            if (!File.Exists(cpkPath))
            {
                IsLoading = false;
                StatusMessage = $"BGM file not found: {track.cpkFile}";
                yield break;
            }
            if (!File.Exists(vgmExe))
            {
                IsLoading = false;
                StatusMessage = "vgmstream-cli.exe missing from StreamingAssets/vgmstream/";
                yield break;
            }

            Task<DecodedTrack> decodeTask = Task.Run(() => DecodeCpkWithVgmstream(vgmExe, cpkPath));
            while (!decodeTask.IsCompleted)
                yield return null;

            if (gen != _loadGeneration)
                yield break;

            IsLoading = false;
            DecodedTrack res = decodeTask.Result;
            if (res == null || !string.IsNullOrEmpty(res.Error) || res.Samples == null || res.Samples.Length == 0)
            {
                StatusMessage = $"BGM decode error: {res?.Error ?? "empty"}";
                Debug.LogWarning($"[AgaViewer] {StatusMessage}");
                // Keep the selection on the track that is actually still playing
                if (_activeClip != null && _clipTrackIndex >= 0)
                    CurrentIndex = _clipTrackIndex;
                yield break;
            }

            if (_source.isPlaying) _source.Stop();
            _source.clip = null;
            if (_activeClip != null)
                Destroy(_activeClip);

            int channels = Mathf.Max(1, res.Channels);
            int sampleFrames = res.Samples.Length / channels;
            int loopStart = Mathf.Clamp(res.LoopStartSample, 0, Math.Max(0, sampleFrames - 1));
            int loopEnd = Mathf.Clamp(res.LoopEndSample, 0, sampleFrames);
            bool hasLoop = loopEnd > loopStart + res.SampleRate / 2;

            float[] clipData = res.Samples;
            int clipFrames = sampleFrames;
            if (hasLoop)
            {
                // Clip = [0, loopEnd) followed by a copy of [loopStart, loopStart + pad).
                // The audio just past loopEnd is identical to the audio at loopStart, so the per-frame
                // jump in Update() is seamless however late in the frame it lands, and the clip can no
                // longer wrap back to the intro when loopEnd == end of stream.
                int padFrames = Math.Min(Math.Max(1, res.SampleRate * 2), loopEnd - loopStart);
                clipFrames = loopEnd + padFrames;
                clipData = new float[clipFrames * channels];
                Array.Copy(res.Samples, 0, clipData, 0, loopEnd * channels);
                Array.Copy(res.Samples, loopStart * channels, clipData, loopEnd * channels, padFrames * channels);
            }
            else if (res.Samples.Length != sampleFrames * channels)
            {
                clipData = new float[sampleFrames * channels];
                Array.Copy(res.Samples, clipData, clipData.Length);
            }

            _activeClip = AudioClip.Create(track.bgmId, clipFrames, channels, res.SampleRate, false);
            _activeClip.SetData(clipData, 0);

            _loopStartSample = loopStart;
            _loopEndSample = loopEnd;
            _hasLoopPoints = hasLoop;
            _clipTrackIndex = index;

            _source.clip = _activeClip;
            _source.loop = true;
            _source.timeSamples = 0;
            SyncAudioSettings();
            _source.Play();

            StatusMessage = track.displayName;
        }

        private void Update()
        {
            // CRIWARE loop (loopEnd -> loopStart). The clip carries a copy of the loop-start audio past
            // loopEnd, so jumping back by the measured overshoot is seamless at any frame timing.
            if (_hasLoopPoints && _source != null && _source.isPlaying && _activeClip != null)
            {
                int pos = _source.timeSamples;
                if (pos >= _loopEndSample)
                {
                    int overshoot = pos - _loopEndSample;
                    int next = _loopStartSample + overshoot;
                    if (next < _activeClip.samples)
                        _source.timeSamples = next;
                }
            }
        }

        private static DecodedTrack DecodeCpkWithVgmstream(string vgmExe, string cpkPath)
        {
            string tempAwb = null;
            try
            {
                byte[] raw;
                using (var fs = new FileStream(cpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    raw = new byte[fs.Length];
                    int offset = 0;
                    while (offset < raw.Length)
                    {
                        int n = fs.Read(raw, offset, raw.Length - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                }

                // Locate embedded AFS2 (AWB) or HCA header inside the CPK container
                int sliceOffset = FindMagic(raw, (byte)'A', (byte)'F', (byte)'S', (byte)'2');
                string ext = ".awb";
                if (sliceOffset < 0)
                {
                    sliceOffset = FindMagic(raw, (byte)'H', (byte)'C', (byte)'A', 0);
                    ext = ".hca";
                }
                if (sliceOffset < 0)
                    return new DecodedTrack { Error = "No AFS2/HCA audio stream found inside CPK." };

                tempAwb = Path.Combine(Path.GetTempPath(), $"agaviewer_bgm_{Guid.NewGuid():N}{ext}");
                using (var outFs = new FileStream(tempAwb, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    outFs.Write(raw, sliceOffset, raw.Length - sliceOffset);
                }

                // 1. Read exact native loop points via vgmstream-cli -m
                int loopStart = 0, loopEnd = 0;
                var metaPsi = new ProcessStartInfo
                {
                    FileName = vgmExe,
                    Arguments = $"-m \"{tempAwb}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(metaPsi))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine(); // drain stderr so a full pipe can never block vgmstream
                    string metaText = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(10000)) TryKill(p);
                    var mStart = LoopStartRegex.Match(metaText);
                    var mEnd = LoopEndRegex.Match(metaText);
                    if (mStart.Success) int.TryParse(mStart.Groups[1].Value, out loopStart);
                    if (mEnd.Success) int.TryParse(mEnd.Groups[1].Value, out loopEnd);
                }

                // 2. Decode single full pass raw 16-bit PCM WAV directly to stdout pipe (-i -p)
                var decPsi = new ProcessStartInfo
                {
                    FileName = vgmExe,
                    Arguments = $"-i -p \"{tempAwb}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                byte[] wavBytes;
                using (var p = Process.Start(decPsi))
                using (var ms = new MemoryStream(16 * 1024 * 1024))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine(); // drain stderr so a full pipe can never block vgmstream
                    p.StandardOutput.BaseStream.CopyTo(ms);
                    if (!p.WaitForExit(30000)) TryKill(p);
                    wavBytes = ms.ToArray();
                }

                if (!TryParsePcmWav(wavBytes, out float[] samples, out int channels, out int sampleRate, out string wavErr))
                    return new DecodedTrack { Error = wavErr };

                return new DecodedTrack
                {
                    Samples = samples,
                    Channels = channels,
                    SampleRate = sampleRate,
                    LoopStartSample = loopStart,
                    LoopEndSample = loopEnd
                };
            }
            catch (Exception ex)
            {
                return new DecodedTrack { Error = ex.Message };
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempAwb))
                {
                    try { File.Delete(tempAwb); } catch { }
                }
            }
        }

        private static void TryKill(Process p)
        {
            try
            {
                if (!p.HasExited)
                    p.Kill();
            }
            catch { }
        }

        private static int FindMagic(byte[] data, byte b0, byte b1, byte b2, byte b3)
        {
            int limit = Math.Min(data.Length - 4, 262144);
            for (int i = 0; i <= limit; i++)
            {
                if (data[i] == b0 && data[i + 1] == b1 && data[i + 2] == b2 && data[i + 3] == b3)
                    return i;
            }
            return -1;
        }

        private static bool TryParsePcmWav(byte[] wav, out float[] samples, out int channels, out int sampleRate, out string error)
        {
            samples = null;
            channels = 2;
            sampleRate = 44100;
            error = null;

            if (wav == null || wav.Length < 44 || wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F')
            {
                error = "Invalid WAV output from vgmstream.";
                return false;
            }

            int pos = 12;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            while (pos + 8 <= wav.Length)
            {
                uint chunkId = BitConverter.ToUInt32(wav, pos);
                int chunkSize = BitConverter.ToInt32(wav, pos + 4);
                pos += 8;
                if (chunkSize < 0) chunkSize = wav.Length - pos;

                // "fmt "
                if (chunkId == 0x20746D66u && pos + 16 <= wav.Length)
                {
                    channels = BitConverter.ToInt16(wav, pos + 2);
                    sampleRate = BitConverter.ToInt32(wav, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(wav, pos + 14);
                }
                // "data"
                else if (chunkId == 0x61746164u)
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, wav.Length - pos);
                    if (dataSize <= 0) dataSize = wav.Length - pos;
                    break;
                }

                pos += chunkSize + (chunkSize & 1);
            }

            if (dataOffset < 0 || dataSize <= 0)
            {
                error = "WAV missing PCM data chunk.";
                return false;
            }

            if (bitsPerSample == 16)
            {
                int totalSamples = dataSize / 2;
                samples = new float[totalSamples];
                const float inv = 1f / 32768f;
                int idx = dataOffset;
                for (int i = 0; i < totalSamples; i++)
                {
                    short s = (short)(wav[idx] | (wav[idx + 1] << 8));
                    samples[i] = s * inv;
                    idx += 2;
                }
                return true;
            }

            error = $"Unsupported WAV bit depth: {bitsPerSample}";
            return false;
        }

        private void OnDestroy()
        {
            Stop();
        }
    }
}
