# Third-party components

PocketAdmin includes software from the projects below. License terms and attribution are available from each upstream project. The terminal kit also includes the original license texts in the APK under assets/terminal.

| Component | License | Upstream |
|---|---|---|
| .NET and .NET MAUI | MIT | https://github.com/dotnet/maui/blob/main/LICENSE.TXT |
| Microsoft.Data.Sqlite | MIT | https://github.com/dotnet/efcore/blob/main/LICENSE.txt |
| SQLitePCLRaw | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw/blob/main/LICENSE.TXT |
| SQLite | Public domain | https://sqlite.org/copyright.html |
| SSH.NET | MIT | https://github.com/sshnet/SSH.NET/blob/develop/LICENSE |
| Bouncy Castle for .NET | Bouncy Castle License, based on MIT | https://www.bouncycastle.org/about/license/ |
| xterm.js and addon-fit | MIT | https://github.com/xtermjs/xterm.js/blob/master/LICENSE |
| AndroidX libraries | Apache-2.0 | https://source.android.com/docs/setup/about/licenses |
| Open Sans | Apache-2.0 for the font assets shipped by the MAUI template | https://github.com/googlefonts/opensans |

Binary dependencies are resolved by the Android restore. See the resolved package list with dotnet list package --include-transitive. xterm.js 6.0.0 and addon-fit 0.11.0 are vendored directly. The automated terminal tests use @xterm/headless 6.0.0.
