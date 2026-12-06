#if LOCAL_RACE_TEST
using System;

namespace LiveSplit.TheRun.Races;

internal static class LocalRaceTest
{
    internal const string Http = "http://127.0.0.1:48650";
    internal const string WebSocket = "ws://127.0.0.1:48650";
    internal const string Session = "phase65-fictional-runner";
    internal static bool IsOrigin(Uri uri) => uri.Scheme == Uri.UriSchemeHttp &&
        uri.Host == "127.0.0.1" && uri.Port == 48650 && uri.UserInfo.Length == 0;
}
#endif
