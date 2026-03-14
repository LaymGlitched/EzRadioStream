using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

namespace EzRadioStream
{
    [BepInPlugin("com.laymxd.ezradiostream", "EzStream", "2.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static new ManualLogSource Logger;

        static int streamChannelIndex = -1;
        static AudioClip streamClip;
        static bool streamReady = false;
        static RadioChannel streamChannel;

        static RadioStreamPlayer streamPlayer = new RadioStreamPlayer();

        ConfigEntry<string> STREAM_URL;
        ConfigEntry<string> METADATA_URL;

        CoroutineRunner runner;

        void Awake()
        {
            Logger = base.Logger;
            Logger.LogInfo("EzRadioStream loaded");

            STREAM_URL = Config.Bind(
                "General",
                "STREAM_URL",
                "",
                "The url to stream 107.7fm from. (required for functionality)"
            );
            STREAM_URL = Config.Bind(
                "General",
                "METADATA_URL",
                "",
                "the mod can display the song in the radio hud if your stream provides metadata. The url to grab metadata from."
            );

            Harmony.CreateAndPatchAll(typeof(Plugin));
            Harmony.CreateAndPatchAll(typeof(Patch_RadioUpdate));
            Harmony.CreateAndPatchAll(typeof(Patch_CheckStation));
            Harmony.CreateAndPatchAll(typeof(Patch_DoSignal));
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            string[] menuScenes = { "TitleScreen", "Credits", "Ending", "TrainIntro" };
            if (Array.IndexOf(menuScenes, scene.name) != -1) return;
            if (runner != null) return;

            var obj = new GameObject("EzRadioStream Runner");
            DontDestroyOnLoad(obj);
            runner = obj.AddComponent<CoroutineRunner>();
            runner.StartCoroutine(Setup());
        }

        IEnumerator Setup()
        {
            sRadioSystem radio = null;
            while (radio == null)
            {
                radio = FindObjectOfType<sRadioSystem>();
                yield return null;
            }

            while (radio.channels == null || radio.channels.Count == 0)
                yield return null;

            streamClip = streamPlayer.StartStream(STREAM_URL.Value);
            AddStation(radio);
            streamReady = true;

            // Start polling metadata every 10 seconds
            runner.StartCoroutine(PollMetadata());
        }

        void AddStation(sRadioSystem radio)
        {
            Logger.LogInfo($"Radio stations before mod: {radio.channels.Count}");

            streamChannel = ScriptableObject.CreateInstance<RadioChannel>();
            streamChannel.name = "Internet Radio";
            streamChannel.frequency = 107.7f;
            streamChannel.queue = new AudioClip[] { streamClip };

            radio.channels.Add(streamChannel);
            streamChannelIndex = radio.channels.Count - 1;

            FixSignalManager(radio);
            Logger.LogInfo($"Added station index {streamChannelIndex}");
        }

        IEnumerator PollMetadata()
        {
            while (true)
            {
                using (var req = UnityWebRequest.Get(METADATA_URL.Value))
                {
                    req.timeout = 5;
                    yield return req.SendWebRequest();

                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        string json = req.downloadHandler.text;
                        string displayName = ParseNowPlaying(json);
                        if (!string.IsNullOrEmpty(displayName) && streamChannel != null)
                        {
                            streamChannel.name = displayName;
                            streamChannel.queue[0].name = displayName;
                            Logger.LogInfo($"Now playing: {displayName}");
                        }
                    }
                    else
                    {
                        Logger.LogWarning($"Metadata fetch failed: {req.error}");
                    }
                }

                yield return new WaitForSeconds(10f);
            }
        }

        string ParseNowPlaying(string json)
        {
            try
            {
                string title = ExtractNestedJsonValue(json, "song", "title");
                string artist = ExtractNestedJsonValue(json, "song", "artist");

                if (!string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(title))
                    return $"{title} - {artist}";
                else if (!string.IsNullOrEmpty(title))
                    return title;
                else
                    return null;
            }
            catch
            {
                return null;
            }
        }

        string ExtractNestedJsonValue(string json, string parentKey, string childKey)
        {
            // Find the parent block first
            string parentSearch = $"\"{parentKey}\":{{";
            int parentStart = json.IndexOf(parentSearch, StringComparison.OrdinalIgnoreCase);
            if (parentStart < 0) return null;

            // Then find the child key within it
            string childSearch = $"\"{childKey}\":\"";
            int start = json.IndexOf(childSearch, parentStart, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            start += childSearch.Length;

            int end = json.IndexOf('"', start);
            if (end < 0) return null;

            return json.Substring(start, end - start);
        }

        void FixSignalManager(sRadioSystem radio)
        {
            var manager = FindObjectOfType<RadioSignalManager>();
            if (manager == null) return;

            var old = manager.signalActivators;
            var newArray = new GameObject[radio.channels.Count];
            for (int i = 0; i < old.Length; i++)
                newArray[i] = old[i];

            newArray[newArray.Length - 1] = null;
            manager.signalActivators = newArray;
        }

        public class CoroutineRunner : MonoBehaviour { }

        [HarmonyPatch(typeof(sRadioSystem), "Update")]
        class Patch_RadioUpdate
        {
            static void Postfix(sRadioSystem __instance)
            {
                if (Plugin.streamChannelIndex < 0) return;
                if (__instance.currentChannelIndex != Plugin.streamChannelIndex) return;
                if (!Plugin.streamReady) return;

                var src = __instance.source;

                if (src.clip != Plugin.streamClip)
                {
                    src.clip = Plugin.streamClip;
                    src.loop = true;
                    src.spatialBlend = 0f;
                    src.outputAudioMixerGroup = null;
                    src.Play();
                    Plugin.Logger.LogInfo("Playing live radio stream");
                }
            }
        }

        [HarmonyPatch(typeof(sRadioSystem), "DoSignal")]
        class Patch_DoSignal
        {
            static void Postfix(
                sRadioSystem __instance,
                AudioHighPassFilter ___highPass,
                AudioLowPassFilter ___lowPass,
                AudioSource ___noise)
            {
                if (Plugin.streamChannelIndex < 0) return;
                if (__instance.currentChannelIndex != Plugin.streamChannelIndex) return;

                __instance.source.volume = 1.0f;

                if (___highPass != null) ___highPass.cutoffFrequency = 10f;
                if (___lowPass != null)
                {
                    ___lowPass.cutoffFrequency = 22000f;
                    ___lowPass.lowpassResonanceQ = 1f;
                }
                if (___noise != null) ___noise.volume = 0f;
            }
        }

        [HarmonyPatch(typeof(RadioSignalManager), "CheckStation")]
        class Patch_CheckStation
        {
            static bool Prefix(int index, sRadioSystem ___radio)
            {
                if (index != Plugin.streamChannelIndex) return true;
                ___radio.channels[index].signal = 1f;
                return false;
            }
        }
    }
}