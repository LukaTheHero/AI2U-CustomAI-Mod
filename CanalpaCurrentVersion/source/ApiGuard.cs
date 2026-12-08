// Keeps AI2U's own paid AI endpoints out of the loop while the mod is driving
// the conversation.
//
// The point is not to break the game - it is that a modded session should not
// bill the developers for inference it never uses. SendPatch already returns
// false on the dialogue path, so in a healthy session GetPlayUri is never even
// reached and this guard stays silent. It exists for the paths that skip
// SendToChatGPT: retries, async polling, and anything a future game update
// wires up differently.
//
// How the block works. These are static methods returning a Uri, so rather than
// trying to cancel a UnityWebRequest mid-flight - which would mean fabricating a
// UnityWebRequestAsyncOperation for a Prefix to return - the Postfix simply
// rewrites the address to a dead loopback port. Port 1 refuses instantly, so the
// request fails fast and locally through the game's existing error handling
// instead of hanging on a timeout.
//
// What is deliberately NOT touched: Record, Heartbeat, WifiChecking,
// ServerCondition, Fake, the inbox calls (Fetch/Claim/Love/Delete/Notify/
// MultiCast/Welcome), the metrics calls (EventLog/MetricsLog/Impression/
// PlayFabError), Shop, GachaDraw, Redeem, NameCheck and Newsletter. None of
// those are LLM calls, and blocking them would break login, saves, the store
// and progression for no benefit.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using ChatGPTUtility;
using HarmonyLib;

namespace AI2UCustomAI
{
    internal static class ApiGuard
    {
        static readonly Uri Blocked = new Uri("http://127.0.0.1:1/ai2u-blocked-by-mod");

        static bool _loggedDialogue;

        public static void Install(Harmony h)
        {
            // Keep SandboxPlayGuard and FetchAsyncGuard (only invoked during active requests).
            // PlayGuard (ServerUriBuilder.GetPlayUri) is deliberately NOT patched here because
            // Communicator.Start -> NPCMasterBehavior.CalculateURL calls it at launch to seed _uri;
            // rewriting it at launch caused false warnings AND broke vanilla play if the mod
            // was later disabled mid-scene. Actual outgoing requests are guarded at PostReq below.
            h.PatchAll(typeof(SandboxPlayGuard));
            h.PatchAll(typeof(FetchAsyncGuard));

            try
            {
                const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                MethodInfo nonGen = typeof(Requests).GetMethod(
                    "PostReq",
                    Flags,
                    null,
                    new Type[]
                    {
                        typeof(Uri), typeof(string), typeof(Action<string>),
                        typeof(Action<string, int>), typeof(Action<string>),
                        typeof(Dictionary<string, string>)
                    },
                    null);
                if (nonGen != null)
                {
                    h.Patch(nonGen, prefix: new HarmonyMethod(typeof(ApiGuard), "PostReqPrefix"));
                }
                else
                {
                    Plugin.Log.LogWarning("ApiGuard: Requests.PostReq (non-generic) overload not found.");
                }

                MethodInfo genDef = null;
                foreach (MethodInfo m in typeof(Requests).GetMethods(Flags))
                {
                    if (m.Name == "PostReq" && m.IsGenericMethodDefinition && m.GetParameters().Length == 7)
                    {
                        genDef = m;
                        break;
                    }
                }
                if (genDef != null)
                {
                    h.Patch(genDef.MakeGenericMethod(typeof(ChatGPTRes)),
                        prefix: new HarmonyMethod(typeof(ApiGuard), "PostReqPrefix"));
                    h.Patch(genDef.MakeGenericMethod(typeof(GPTRes)),
                        prefix: new HarmonyMethod(typeof(ApiGuard), "PostReqPrefix"));
                }
                else
                {
                    Plugin.Log.LogWarning("ApiGuard: Requests.PostReq<T> generic overload not found.");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("ApiGuard: request-level fallback guard skipped: " + e.Message);
            }
        }

        static bool BlockDialogue()
        {
            return Plugin.CfgEnabled != null && Plugin.CfgEnabled.Value
                && Plugin.CfgBlockGameAi != null && Plugin.CfgBlockGameAi.Value;
        }

        static bool IsBlockedDialogueUri(Uri uri)
        {
            if (uri == null) return false;
            string p = uri.AbsolutePath ?? "";
            if (p.IndexOf("/summary/", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (p.IndexOf("/memorize/", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return p.IndexOf("/play/", StringComparison.OrdinalIgnoreCase) >= 0
                || p.EndsWith("/play", StringComparison.OrdinalIgnoreCase)
                || p.IndexOf("/sandbox", StringComparison.OrdinalIgnoreCase) >= 0
                || p.IndexOf("/fetchasync", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool PostReqPrefix(Uri uri, Action<string, int> errorCallback, ref IEnumerator __result)
        {
            if (!BlockDialogue()) return true;
            if (!IsBlockedDialogueUri(uri)) return true;

            if (!_loggedDialogue)
            {
                _loggedDialogue = true;
                Plugin.Log.LogWarning("Guard: blocked an AI2U server dialogue fallback request ("
                    + (uri != null ? uri.AbsolutePath : "?") + ") so vanilla billing stayed off.");
            }
            __result = BlockedCoroutine(errorCallback);
            return false;
        }

        static IEnumerator BlockedCoroutine(Action<string, int> errorCallback)
        {
            yield return null;
            if (errorCallback != null)
                errorCallback("Blocked AI2U dialogue server call while Custom AI mod is enabled", 0);
        }

        static void Redirect(ref Uri result, string what)
        {
            result = Blocked;

            if (_loggedDialogue) return;
            _loggedDialogue = true;
            Plugin.Log.LogWarning("Guard: blocked an AI2U dialogue AI call (" + what
                + "). The mod normally replaces this before it gets here.");
        }

        [HarmonyPatch(typeof(ServerUriBuilder), "GetSandBoxPlayUri")]
        static class SandboxPlayGuard
        {
            static void Postfix(ref Uri __result)
            {
                if (BlockDialogue()) Redirect(ref __result, "sandbox play");
            }
        }

        [HarmonyPatch(typeof(ServerUriBuilder), "GetFetchAsyncUri")]
        static class FetchAsyncGuard
        {
            static void Postfix(ref Uri __result)
            {
                if (BlockDialogue()) Redirect(ref __result, "fetchAsync");
            }
        }

        // Summary, envision and memorize used to be redirected to the dead port
        // here. They are not any more, and the difference matters.
        //
        // A redirect only ever suppressed them: the ending screen lost its written
        // summary, and - the trap recorded as open issue 6 - her memory of what you
        // last talked about silently stopped being saved, because MemorizeProcessor
        // writes the _lastTopic_ save key from the reply body and a failed request
        // never produces one. Turning the switch on to save the developers money
        // quietly cost the player a feature, with nothing in the log saying so.
        //
        // Extras.cs now intercepts these three one level lower, at the request
        // itself, and answers them from the user's own endpoint. That never sends
        // anything to AI2U either, so there is nothing left here to block - and if
        // a future game update routes one of them through a sender Extras does not
        // recognise, falling through to their server is a working fallback where a
        // dead port would have been a broken feature.
    }
}
