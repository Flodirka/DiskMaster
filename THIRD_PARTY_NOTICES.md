# Third-party components

The DiskMaster MIT license applies to original project code. It does not replace component licenses.

| Component | Source and terms | Package notice |
| --- | --- | --- |
| rclone 1.76.0 | [Source](https://github.com/rclone/rclone/tree/v1.76.0), MIT | `rclone/COPYING` and `rclone/rclone-README.txt` |
| React and React DOM 18.3.1 | [Source](https://github.com/facebook/react/tree/v18.3.1), MIT | `ui/licenses/react.txt` and `ui/licenses/react-dom.txt` |
| Lucide React 0.468.0 | [Source](https://github.com/lucide-icons/lucide), ISC | `ui/licenses/lucide.txt` |
| Inter font | [Source](https://github.com/rsms/inter), SIL Open Font License 1.1 | `ui/licenses/inter.txt` |
| Microsoft WebView2 SDK 1.0.4314.35 | [NuGet package and terms](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4314.35) | `licenses/webview2-LICENSE.txt` and `licenses/webview2-NOTICE.txt` |
| Windows SDK .NET projections and WinRT runtime | [Windows SDK terms](https://aka.ms/WinSDKLicenseURL), versions recorded in `DiskMaster.deps.json` | Microsoft Corporation; SDK redistributable components |
| Microsoft.Data.Sqlite and supporting .NET libraries | [Source and MIT license](https://github.com/dotnet/runtime), versions recorded in `DiskMaster.deps.json` | `licenses/dotnet-LICENSE.txt` |
| ModelContextProtocol.Core 2.4.0 | [Source and license](https://github.com/modelcontextprotocol/csharp-sdk/tree/4cbf42ef107763f0bc75c358af8cb2dfe47a769a), Apache 2.0 package | `licenses/mcp-LICENSE.txt` |
| SQLitePCLRaw and SQLite | [SQLitePCLRaw source and Apache 2.0 license](https://github.com/ericsink/SQLitePCL.raw), [SQLite public domain dedication](https://sqlite.org/copyright.html) | `licenses/sqlitepclraw-LICENSE.txt` |

The interface build copies dependency notices into `ui/licenses` and links retained JavaScript license comments from the generated bundles. The .NET Desktop Runtime and WebView2 Runtime are installed separately under their publishers' terms.
