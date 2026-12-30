using Microsoft.JSInterop;
namespace SekibanDcbOrleansAws.Web;

/// <summary>Opens and closes the Bootstrap dialogs of the pages.</summary>
public static class ModalInterop
{
    public static Task ShowModalAsync(this IJSRuntime js, string elementId) =>
        RunAsync(js, $"new bootstrap.Modal(document.getElementById('{elementId}')).show()");

    public static Task HideModalAsync(this IJSRuntime js, string elementId) =>
        RunAsync(js, $"bootstrap.Modal.getInstance(document.getElementById('{elementId}'))?.hide()");

    private static async Task RunAsync(IJSRuntime js, string script)
    {
        try
        {
            await js.InvokeVoidAsync("eval", script);
        }
        catch (JSDisconnectedException)
        {
            // The browser is gone, so there is no dialog to change.
        }
    }
}
