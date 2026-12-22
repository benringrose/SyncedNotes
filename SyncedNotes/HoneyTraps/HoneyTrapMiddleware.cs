using Microsoft.AspNetCore.Identity;
using SyncedNotes.Data;
using SyncedNotes.Endpoints;
using SyncedNotes.Infrastructure;

namespace SyncedNotes.HoneyTraps;

/// <summary>Turns away visitors whose IP address is blocked, before anything else runs.</summary>
public sealed class BlockedAddressMiddleware(RequestDelegate next, BlockList blocks)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (await blocks.IsBlockedAsync(context.Connection.RemoteIpAddress))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("Access denied.");
            return;
        }
        await next(context);
    }
}

/// <summary>
/// The traps with a URL: decoy pages, decoy APIs and the hidden link. Runs after routing and authentication, so it only
/// sees requests that nothing in the app answers, and knows who's signed in.
/// </summary>
public sealed class HoneyTrapMiddleware(RequestDelegate next, TrapRules rules)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint() is null &&
            rules.MatchPath(context.Request.Path) is { } trap &&
            TrapRules.IsDeliberate(context.Request))
        {
            await context.RequestServices.GetRequiredService<HoneyTrapService>().TriggerAsync(context, trap);
        }
        // The trap answers like any other address that doesn't exist, so it doesn't give itself away.
        await next(context);
    }
}

/// <summary>What the sign-in, recovery and registration forms send, as far as the traps are concerned.</summary>
public interface ISignInForm
{
    string? UserName { get; }

    /// <summary>The invisible form field. Its name is one that bots fill in, but browsers' autofill doesn't.</summary>
    string? Referral { get; }
}

/// <summary>The traps in the sign-in forms: the hidden field, and usernames that only an intruder would try.</summary>
public sealed class HoneyTrapFormFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (context.Arguments.OfType<ISignInForm>().FirstOrDefault() is not { } form) return await next(context);

        var services = context.HttpContext.RequestServices;
        TrapKind trap;
        string? input;
        if (!string.IsNullOrWhiteSpace(form.Referral))
        {
            (trap, input) = (TrapKind.HiddenField, form.Referral);
        }
        else if (form is not RegisterOptionsRequest && TrapRules.IsDecoyUserName(form.UserName) &&
                 // Someone may really be called "admin" here.
                 await services.GetRequiredService<UserManager<AppUser>>().FindByNameAsync(form.UserName!.Trim()) is null)
        {
            (trap, input) = (TrapKind.DecoyUserName, form.UserName);
        }
        else
        {
            return await next(context);
        }

        await services.GetRequiredService<HoneyTrapService>().TriggerAsync(context.HttpContext, trap, input);
        return ApiProblems.Forbidden("Access denied.");
    }
}
