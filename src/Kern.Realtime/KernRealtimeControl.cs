namespace Kern.Realtime;

internal static class KernRealtimeControl
{
    public const string ControlChannel = "_kern:control";
    public const string RevokeSessionEvent = "revoke:session";
    public const string RevokeUserEvent = "revoke:user";
    public const string SessionIdClaimType = "kern:sid";
}
