using Microsoft.JSInterop;
namespace OrleansSekiban.Web;

public static class ModalInterop
{
    /// <summary>Calls one of the dialog functions of App.razor.</summary>
    public static async Task InvokeModalAsync(this IJSRuntime js, string function, string argument)
    {
        try
        {
            await js.InvokeVoidAsync(function, argument);
        }
        catch (JSDisconnectedException)
        {
            // The browser is gone, so there is no dialog to change.
        }
    }
}
