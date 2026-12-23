using System;
using System.Collections.Concurrent;
using UnityEngine;

namespace DirectorJP;

// The plugin's work on FM's main thread: the relay's requests and the passive collection of the club data.
public class MainLoop : MonoBehaviour
{
    public MainLoop(IntPtr ptr) : base(ptr) { }

    internal static readonly ConcurrentQueue<Action> MainThread = new();

    float m_nextScan;

    void Update()
    {
        try
        {
            while (MainThread.TryDequeue(out var a))
                try { a(); } catch (Exception e) { Plugin.Log.LogError($"main loop task: {e}"); }

            if (Fetch.Enabled) Fetch.Tick();

            if (Time.unscaledTime >= m_nextScan)
            {
                m_nextScan = Time.unscaledTime + 1.5f;
                Recruit.TickRegistration();
                Recruit.TickTransfers();
            }
        }
        catch (Exception e) { Plugin.Log.LogError($"main loop: {e}"); }
    }
}
