using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Plexa.Web.Infrastructure;

/// <summary>Reglas transversales de seguridad y errores: cabeceras, límites de intentos y sesión caducada.</summary>
public static class Hardening
{
    public const string AuthRateLimit = "auth";

    // Alpine evalúa expresiones en el navegador, de ahí 'unsafe-eval'; el resto queda limitado al propio sitio.
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; object-src 'none'; " +
        "base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
                headers["Content-Security-Policy"] = ContentSecurityPolicy;
                return Task.CompletedTask;
            });
            return next(context);
        });

    /// <summary>Limita por IP los formularios públicos (login, recuperación, invitaciones).</summary>
    public static IServiceCollection AddAuthRateLimiter(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(AuthRateLimit, context =>
            {
                var limit = context.RequestServices.GetRequiredService<IConfiguration>()
                    .GetValue("RateLimiting:AuthPerMinute", 20);
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
            });
        });

    public static bool IsApi(this PathString path) => path.StartsWithSegments("/api");

    private static bool IsBackgroundRequest(HttpRequest request) =>
        request.Path.IsApi() || request.Headers.ContainsKey("X-Requested-With");

    /// <summary>
    /// Sesión caducada: una redirección normal haría que htmx incrustara el login dentro de la página,
    /// así que se le pide navegar; las peticiones JSON reciben un 401 limpio.
    /// </summary>
    public static Task OnRedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (context.Request.IsHtmx())
        {
            var current = context.Request.Headers["HX-Current-URL"].ToString();
            var returnUrl = Uri.TryCreate(current, UriKind.Absolute, out var uri) ? uri.PathAndQuery : "/dashboard";
            context.Response.Headers["HX-Redirect"] = $"/login?ReturnUrl={Uri.EscapeDataString(returnUrl)}";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else if (IsBackgroundRequest(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }

        return Task.CompletedTask;
    }

    /// <summary>El 403 se responde como tal (con su página propia), sin cambiar la URL.</summary>
    public static Task OnRedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

/// <summary>Traduce excepciones esperables a su código HTTP: no encontrado (404) y edición simultánea (409).</summary>
public sealed class ExpectedExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        switch (context.Exception)
        {
            case KeyNotFoundException:
                context.Result = new StatusCodeResult(StatusCodes.Status404NotFound);
                context.ExceptionHandled = true;
                break;
            case DbUpdateConcurrencyException:
                context.HttpContext.Response.Toast("error", "Someone else changed this at the same time. Reload and try again.");
                context.Result = new StatusCodeResult(StatusCodes.Status409Conflict);
                context.ExceptionHandled = true;
                break;
        }
    }
}

/// <summary>
/// Los <c>input type="number"</c> envían siempre punto decimal, sea cual sea el idioma. El binder por defecto
/// usa la cultura activa y en español convertía "2.5" en 25.
/// </summary>
public sealed class InvariantDecimalModelBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context) =>
        context.Metadata.UnderlyingOrModelType == typeof(decimal) ? new Binder() : null;

    private sealed class Binder : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext context)
        {
            var result = context.ValueProvider.GetValue(context.ModelName);
            if (result == ValueProviderResult.None)
            {
                return Task.CompletedTask;
            }

            context.ModelState.SetModelValue(context.ModelName, result);
            var raw = result.FirstValue?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                if (context.ModelMetadata.IsReferenceOrNullableType)
                {
                    context.Result = ModelBindingResult.Success(null);
                }
                else
                {
                    AddError(context);
                }

                return Task.CompletedTask;
            }

            var normalized = raw.Contains('.') ? raw : raw.Replace(',', '.');
            if (decimal.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                context.Result = ModelBindingResult.Success(value);
            }
            else
            {
                AddError(context);
            }

            return Task.CompletedTask;
        }

        private static void AddError(ModelBindingContext context) =>
            context.ModelState.TryAddModelError(context.ModelName, context.HttpContext.Message("Enter a valid number."));
    }
}
