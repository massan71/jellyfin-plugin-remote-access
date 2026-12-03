using System.Net;
using Jellyfin.Plugin.RemoteAccess.Logins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.RemoteAccess.Api;

/// <summary>
/// Page opened from the ntfy notification to approve or deny a new device. It needs no login:
/// the random, one-time code in the link is the authorization.
/// The GET only shows the details; the decision is a POST, so link previews cannot approve by accident.
/// </summary>
[ApiController]
[Route("RemoteAccessWizard/Approve")]
[AllowAnonymous]
public class DeviceApprovalPageController : ControllerBase
{
    private readonly LoginGuard _guard;

    public DeviceApprovalPageController(LoginGuard guard)
    {
        _guard = guard;
    }

    [HttpGet]
    public ContentResult Show([FromQuery] string? code)
    {
        if (_guard.FindPending(code) is not { } p)
        {
            return Page("Link expired", "<p>This link is no longer valid: it was already used or has expired (24 hours).</p>");
        }

        var c = WebUtility.HtmlEncode(p.Code);
        return Page(
            "New device",
            $"""
            <p><b>{Enc(p.UserName)}</b> signed in from a new device:</p>
            <ul>
              <li>Device: <b>{Enc(p.DeviceName)}</b></li>
              <li>App: {Enc(p.Client)}</li>
              <li>IP: {Enc(p.RemoteIp)}</li>
              <li>Time: {p.CreatedUtc:yyyy-MM-dd HH:mm} UTC</li>
            </ul>
            <form method="post">
              <input type="hidden" name="code" value="{c}">
              <button name="decision" value="approve" class="ok">Approve</button>
              <button name="decision" value="deny" class="no">Deny</button>
            </form>
            """);
    }

    [HttpPost]
    [Consumes("application/x-www-form-urlencoded")]
    public ContentResult Decide([FromForm] string? code, [FromForm] string? decision)
    {
        if (decision == "approve" && _guard.Approve(code) is { } approved)
        {
            return Page(
                "Device approved",
                $"<p>✅ <b>{Enc(approved.DeviceName)}</b> can now be used by {Enc(approved.UserName)} from the Internet.</p>"
                + "<p>Sign in again on the device.</p>");
        }

        if (decision == "deny" && _guard.Deny(code) is { } denied)
        {
            return Page(
                "Device denied",
                $"<p>⛔ The device stays blocked.</p><p>If it was not you, <b>change the password of {Enc(denied.UserName)}</b> right away.</p>");
        }

        return Page("Link expired", "<p>This link is no longer valid: it was already used or has expired (24 hours).</p>");
    }

    private static string Enc(string value) => WebUtility.HtmlEncode(value);

    private ContentResult Page(string title, string body)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return new ContentResult
        {
            ContentType = "text/html; charset=utf-8",
            Content = $$"""
                <!DOCTYPE html>
                <html lang="en"><head><meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="robots" content="noindex">
                <title>{{Enc(title)}} · Jellyfin</title>
                <style>
                  body { font-family: -apple-system, system-ui, sans-serif; background: #101010; color: #eee; margin: 0; padding: 24px; }
                  main { max-width: 480px; margin: 0 auto; background: #1c1c1c; border-radius: 12px; padding: 24px; }
                  h1 { font-size: 1.4em; margin-top: 0; }
                  li { margin: 4px 0; }
                  button { font-size: 1.1em; padding: 12px 24px; border: 0; border-radius: 8px; margin: 8px 8px 0 0; color: #fff; cursor: pointer; }
                  .ok { background: #00a4dc; } .no { background: #c62828; }
                </style></head>
                <body><main><h1>{{Enc(title)}}</h1>{{body}}</main></body></html>
                """
        };
    }
}
