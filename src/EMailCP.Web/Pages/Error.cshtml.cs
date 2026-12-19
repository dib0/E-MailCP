using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages;

/// <summary>Shows what happened without technical details; those are in the server log.</summary>
[IgnoreAntiforgeryToken]
public sealed class ErrorModel : PageModel
{
    public string Heading { get; private set; } = "";
    public string Explanation { get; private set; } = "";

    public void OnGet(int? code) => Show(code);

    public void OnPost(int? code) => Show(code);

    private void Show(int? code) => (Heading, Explanation) = code switch
    {
        StatusCodes.Status400BadRequest => ("Request refused", "The request was not valid. Go back, reload the page and try again."),
        StatusCodes.Status404NotFound => ("Not found", "This page does not exist."),
        StatusCodes.Status429TooManyRequests => ("Too many attempts", "Wait a minute and try again."),
        _ => ("Something went wrong", "The problem has been logged. Try again later."),
    };
}
