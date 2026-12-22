using System;
using System.Reflection;
using HarmonyLib;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Fail-closed multiplayer transport discriminator for channel 49231 (Leonid storm sync).
    /// In SE 1.211, SendMessageToOthers from a non-server client invokes ModMessageBroadcastReliable,
    /// which relays the packet to every other client stamped with senderSteamId = Sync.ServerId (Owner),
    /// bypassing IsUserAdmin(senderSteamId). Clients therefore ONLY accept channel 49231 inside
    /// ModMessageBroadcastReliableFromServer (which Keen's replication server blocks clients from forging),
    /// and a Listen Server ONLY accepts client requests arriving via ModMessageServerReliable (which
    /// preserves the authentic originating senderSteamId and never auto-broadcasts).
    /// </summary>
    public static class LeonidNetHooks
    {
        [ThreadStatic] static int _serverBroadcastDepth;
        [ThreadStatic] static int _serverReliableDepth;

        static volatile bool _installed;
        static volatile string _lastFault;
        static MethodInfo _broadcastFromServerMethod;
        static MethodInfo _serverReliableMethod;
        static readonly MethodInfo BroadcastPrefixMethod = typeof(LeonidNetHooks).GetMethod(nameof(BroadcastFromServerPrefix), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo BroadcastFinalizerMethod = typeof(LeonidNetHooks).GetMethod(nameof(BroadcastFromServerFinalizer), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo ServerPrefixMethod = typeof(LeonidNetHooks).GetMethod(nameof(ServerReliablePrefix), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo ServerFinalizerMethod = typeof(LeonidNetHooks).GetMethod(nameof(ServerReliableFinalizer), BindingFlags.Static | BindingFlags.NonPublic);

        public static bool IsInstalled { get { return _installed; } }
        public static string LastFault { get { return _lastFault; } }
        public static bool InServerBroadcast { get { return _serverBroadcastDepth > 0; } }
        public static bool InServerReliable { get { return _serverReliableDepth > 0; } }

        /// <summary>
        /// Pure fail-closed authorization gate for incoming channel 49231 packets (unit-tested directly).
        /// - Receiving client (!isServer): accepts ONLY authentic server broadcasts (inServerBroadcast && fromServer).
        /// - Listen Server (isServer): accepts ONLY direct client-to-server ModMessageServerReliable from a verified admin.
        /// </summary>
        public static bool ShouldAcceptIncoming(
            bool hooksInstalled,
            bool isServer,
            bool inServerBroadcast,
            bool inServerReliable,
            bool fromServer,
            bool senderIsAdmin)
        {
            if (!hooksInstalled)
                return false;
            if (!isServer)
                return inServerBroadcast && fromServer;
            return inServerReliable && senderIsAdmin;
        }

        public static bool ProbeSandboxGame(Func<string, Type> typeResolver, out MethodInfo broadcastFromServer, out MethodInfo serverReliable)
        {
            broadcastFromServer = null;
            serverReliable = null;
            if (typeResolver == null) return false;
            Type mpType = typeResolver("Sandbox.ModAPI.MyModAPIHelper+MyMultiplayer");
            if (mpType == null) return false;
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            broadcastFromServer = mpType.GetMethod("ModMessageBroadcastReliableFromServer", Flags, null,
                new[] { typeof(ushort), typeof(byte[]) }, null);
            serverReliable = mpType.GetMethod("ModMessageServerReliable", Flags, null,
                new[] { typeof(ushort), typeof(byte[]), typeof(ulong) }, null);
            return broadcastFromServer != null && serverReliable != null;
        }

        public static bool Install(Harmony harmony, Action<string> log)
        {
            if (_installed) return true;
            if (harmony == null) return false;
            try
            {
                Assembly sandboxGame = typeof(Sandbox.ModAPI.MyModAPIHelper).Assembly;
                MethodInfo broadcastMethod, serverMethod;
                if (!ProbeSandboxGame(n => sandboxGame.GetType(n, false), out broadcastMethod, out serverMethod))
                {
                    _lastFault = "MyModAPIHelper+MyMultiplayer ModMessage methods not found";
                    if (log != null) log("LeonidNetHooks disabled (fail-closed): " + _lastFault);
                    return false;
                }

                harmony.Patch(broadcastMethod,
                    prefix: new HarmonyMethod(BroadcastPrefixMethod),
                    finalizer: new HarmonyMethod(BroadcastFinalizerMethod));
                harmony.Patch(serverMethod,
                    prefix: new HarmonyMethod(ServerPrefixMethod),
                    finalizer: new HarmonyMethod(ServerFinalizerMethod));

                _broadcastFromServerMethod = broadcastMethod;
                _serverReliableMethod = serverMethod;
                _installed = true;
                _lastFault = null;
                return true;
            }
            catch (Exception ex)
            {
                _lastFault = ex.Message;
                Uninstall(harmony);
                if (log != null) log("LeonidNetHooks install failed (fail-closed): " + ex.Message);
                return false;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            try
            {
                if (harmony != null)
                {
                    if (_broadcastFromServerMethod != null)
                    {
                        try { harmony.Unpatch(_broadcastFromServerMethod, BroadcastPrefixMethod); } catch { }
                        try { harmony.Unpatch(_broadcastFromServerMethod, BroadcastFinalizerMethod); } catch { }
                    }
                    if (_serverReliableMethod != null)
                    {
                        try { harmony.Unpatch(_serverReliableMethod, ServerPrefixMethod); } catch { }
                        try { harmony.Unpatch(_serverReliableMethod, ServerFinalizerMethod); } catch { }
                    }
                }
            }
            catch { }
            _broadcastFromServerMethod = null;
            _serverReliableMethod = null;
            _installed = false;
        }

        static void BroadcastFromServerPrefix(ushort __0)
        {
            if (__0 == LeonidScheduleCore.NetChannelId)
                _serverBroadcastDepth++;
        }

        static Exception BroadcastFromServerFinalizer(ushort __0, Exception __exception)
        {
            if (__0 == LeonidScheduleCore.NetChannelId && _serverBroadcastDepth > 0)
                _serverBroadcastDepth--;
            return __exception;
        }

        static void ServerReliablePrefix(ushort __0)
        {
            if (__0 == LeonidScheduleCore.NetChannelId)
                _serverReliableDepth++;
        }

        static Exception ServerReliableFinalizer(ushort __0, Exception __exception)
        {
            if (__0 == LeonidScheduleCore.NetChannelId && _serverReliableDepth > 0)
                _serverReliableDepth--;
            return __exception;
        }
    }
}
