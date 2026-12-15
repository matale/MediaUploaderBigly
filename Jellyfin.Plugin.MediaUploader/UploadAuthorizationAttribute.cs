namespace Jellyfin.Plugin.MediaUploader;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Applies Jellyfin's default authorization policy (the same check as <c>[Authorize]</c>)
/// unless the administrator turned off <see cref="Configuration.PluginConfiguration.RequireAuthentication"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class UploadAuthorizationAttribute : Attribute, IAsyncAuthorizationFilter
{
    /// <inheritdoc />
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (Plugin.Instance?.Configuration.RequireAuthentication == false)
        {
            return;
        }

        var services = context.HttpContext.RequestServices;
        var policy = await services.GetRequiredService<IAuthorizationPolicyProvider>().GetDefaultPolicyAsync().ConfigureAwait(false);
        var evaluator = services.GetRequiredService<IPolicyEvaluator>();
        var authentication = await evaluator.AuthenticateAsync(policy, context.HttpContext).ConfigureAwait(false);
        var authorization = await evaluator.AuthorizeAsync(policy, authentication, context.HttpContext, null).ConfigureAwait(false);

        if (authorization.Challenged)
        {
            context.Result = new UnauthorizedObjectResult("A valid Jellyfin API key or access token is required.");
        }
        else if (authorization.Forbidden)
        {
            context.Result = new ObjectResult("This account is not allowed to upload.") { StatusCode = 403 };
        }
    }
}
