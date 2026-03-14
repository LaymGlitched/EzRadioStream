using NAudio.Wave;
using System;
using System.Threading;
using UnityEngine;

namespace EzRadioStream
{
    public class RadioStreamPlayer
    {
        const int SAMPLE_RATE = 44100;
        const int CHANNELS = 2;
        const int RING_SIZE_SAMPLES = SAMPLE_RATE * CHANNELS * 10; // 10s ring buffer
        const int PRIME_THRESHOLD = SAMPLE_RATE * CHANNELS / 4;    // 0.25s before playback starts
        const int TARGET_BUFFER = SAMPLE_RATE * CHANNELS * 2;      // try to keep 2s ahead
        const int MAX_BUFFER = SAMPLE_RATE * CHANNELS * 4;         // if we exceed 4s, drain back to target

        private MediaFoundationReader reader;
        private IWaveProvider resampler;

        private Thread streamThread;
        private float[] ringBuffer = new float[RING_SIZE_SAMPLES];
        private int writePos = 0;
        private int readPos = 0;
        private volatile int samplesAvailable = 0;

        private readonly object writeLock = new object();
        private volatile bool isPrimed = false;
        private bool isRunning = false;

        public AudioClip StartStream(string url)
        {
            if (isRunning) return null;

            isRunning = true;

            // Large enough that Unity never naturally loops it
            AudioClip clip = AudioClip.Create("InternetStream", SAMPLE_RATE * 300, CHANNELS, SAMPLE_RATE, true, OnAudioRead);

            streamThread = new Thread(() => StreamWorker(url));
            streamThread.IsBackground = true;
            streamThread.Priority = System.Threading.ThreadPriority.AboveNormal;
            streamThread.Start();

            return clip;
        }

        private void StreamWorker(string url)
        {
            try
            {
                reader = new MediaFoundationReader(url);

                var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(SAMPLE_RATE, CHANNELS);
                resampler = new MediaFoundationResampler(reader, floatFormat)
                {
                    ResamplerQuality = 60
                };

                byte[] byteBuffer = new byte[16384];

                while (isRunning)
                {
                    int bytesRead = resampler.Read(byteBuffer, 0, byteBuffer.Length);
                    if (bytesRead <= 0) { Thread.Sleep(50); continue; }

                    int samplesRead = bytesRead / 4;
                    samplesRead -= samplesRead % CHANNELS;

                    lock (writeLock)
                    {
                        // If buffer is way ahead, skip incoming data to resync
                        // rather than letting it pile up and stutter later
                        if (samplesAvailable > MAX_BUFFER)
                        {
                            int drain = samplesAvailable - TARGET_BUFFER;
                            drain -= drain % CHANNELS;
                            readPos = (readPos + drain) % RING_SIZE_SAMPLES;
                            samplesAvailable -= drain;
                            Plugin.Logger.LogInfo($"Buffer drift corrected, drained {drain} samples");
                        }

                        int frames = samplesRead / CHANNELS;
                        for (int i = 0; i < frames; i++)
                        {
                            if (samplesAvailable <= RING_SIZE_SAMPLES - CHANNELS)
                            {
                                for (int c = 0; c < CHANNELS; c++)
                                {
                                    int byteIndex = (i * CHANNELS + c) * 4;
                                    float sample = BitConverter.ToSingle(byteBuffer, byteIndex);
                                    ringBuffer[writePos] = sample;
                                    writePos = (writePos + 1) % RING_SIZE_SAMPLES;
                                    samplesAvailable++;
                                }
                            }
                        }

                        if (!isPrimed && samplesAvailable >= PRIME_THRESHOLD)
                            isPrimed = true;
                    }

                    // Gentle throttle only when very full
                    if (samplesAvailable > RING_SIZE_SAMPLES * 0.9f)
                        Thread.Sleep(50);
                }
            }
            catch (Exception e)
            {
                if (isRunning) Plugin.Logger.LogError($"Stream Error: {e}");
            }
        }

        private void OnAudioRead(float[] data)
        {
            if (!isPrimed)
            {
                Array.Clear(data, 0, data.Length);
                return;
            }

            lock (writeLock)
            {
                int availableFrames = samplesAvailable / CHANNELS;
                int requestedFrames = data.Length / CHANNELS;
                int framesToProcess = Math.Min(availableFrames, requestedFrames);

                for (int i = 0; i < framesToProcess * CHANNELS; i++)
                {
                    data[i] = ringBuffer[readPos];
                    readPos = (readPos + 1) % RING_SIZE_SAMPLES;
                    samplesAvailable--;
                }

                if (framesToProcess < requestedFrames)
                {
                    for (int i = framesToProcess * CHANNELS; i < data.Length; i++)
                        data[i] = 0f;
                    isPrimed = false;
                }
            }
        }
    }
}