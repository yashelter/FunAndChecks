using System.Collections.Specialized;
using System.Web;
using Microsoft.AspNetCore.Components;

namespace Frontend.Shared.Pages;

internal static class EmailCodeLink
{
    private const string CODE_KEY = "code";
    private const string EMAIL_KEY = "email";
    private const string GUID_FORMAT = "D";

    public static void Fill(NavigationManager navigation, ref string email, ref string code)
    {
        Uri uri = navigation.ToAbsoluteUri(navigation.Uri);
        NameValueCollection fields = HttpUtility.ParseQueryString(uri.Fragment.TrimStart('#'));
        if (Guid.TryParseExact(fields[CODE_KEY], GUID_FORMAT, out Guid parsedCode))
        {
            code = parsedCode.ToString(GUID_FORMAT);
            email = fields[EMAIL_KEY] ?? email;
        }
    }

    public static void Clear(NavigationManager navigation)
    {
        Uri uri = navigation.ToAbsoluteUri(navigation.Uri);
        if (uri.Fragment.Length > 0)
        {
            navigation.NavigateTo(uri.GetLeftPart(UriPartial.Query), replace: true);
        }
    }
}
