using System.Runtime.CompilerServices;
using System.Text;

namespace CSVToBinCreator
{
    internal static class EncodingRegistration
    {
        // Makes legacy code pages (iso-8859-2, windows-1250, ...) available on .NET Core/.NET 5+.
#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Register()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }
}
