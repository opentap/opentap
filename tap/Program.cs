//            Copyright Keysight Technologies 2012-2019
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, you can obtain one at http://mozilla.org/MPL/2.0/.
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using OpenTap;
using OpenTap.Hosting;

namespace tap;

class Program
{
    static void LoadAsm(string asmName)
    {
        var directory = Path.GetDirectoryName(typeof(Program).Assembly.Location);
        var asmPath = Path.Combine(directory, asmName);
        if (!File.Exists(asmPath))
        {
            asmPath = Path.Combine(directory, "Packages", "OpenTAP", asmName);
        }
        if (!File.Exists(asmPath))
        {
            Console.WriteLine($"Missing {asmName}. Please try reinstalling OpenTAP.");
            Environment.Exit(8);
        }
        Assembly.LoadFrom(asmPath);
    }

    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Environment.SetEnvironmentVariable("OPENTAP_INIT_DIRECTORY", Path.GetDirectoryName(typeof(Program).Assembly.Location));

        LoadAsm("OpenTap.Runtime.dll");
        LoadAsm("OpenTap.Cli.dll");
        Run();
    }

    // Keep the CLI and Runtime type reference behind a no-inline boundary
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Run()
    {
        using var context = new ApplicationHost.Builder().Build();
        Action go = context.CreateDelegate(() => OpenTap.Cli.TapEntry.Go());
        go();
    }
}
