using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.Client.NoObf;

namespace MikeFix.Tests;

/// <summary>What a client without a window needs to take tasks for its main thread.</summary>
static class ClientTasks
{
    static readonly string[] queues = ["mainThreadTasks", "reversedQueue", "holdingQueue"];

    public static void Prepare(ClientMain game)
    {
        foreach (string queue in queues) AccessTools.Field(typeof(ClientMain), queue).SetValue(game, new Queue<ClientTask>());
        AccessTools.Field(typeof(ClientMain), nameof(ClientMain.GameLaunchTasks)).SetValue(game, new Queue<ClientTask>());
    }

    public static Queue<ClientTask> Of(ClientMain game) => (Queue<ClientTask>)AccessTools.Field(typeof(ClientMain), "mainThreadTasks").GetValue(game)!;
}
