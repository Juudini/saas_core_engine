using Microsoft.AspNetCore.Mvc;

namespace SaaS.CoreEngine.Api.Controllers;

/// <summary>
/// One error contract for the whole API. Controllers previously answered with
/// ad-hoc { error = "..." } objects while the middleware and exception handlers
/// emitted RFC 7807 problem+json, so clients had to parse two shapes depending
/// on which layer rejected them.
/// </summary>
internal static class ControllerBaseExtensions
{
    public static ObjectResult Problem(this ControllerBase controller, int statusCode, string detail) =>
        controller.Problem(
            detail: detail,
            statusCode: statusCode,
            title: TitleFor(statusCode),
            type: $"https://httpstatuses.io/{statusCode}");

    private static string TitleFor(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "The request is invalid.",
        StatusCodes.Status409Conflict => "The request conflicts with the current state of the resource.",
        StatusCodes.Status412PreconditionFailed => "The resource was modified by another request.",
        _ => "Request failed.",
    };
}
