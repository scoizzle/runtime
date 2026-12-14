// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// An empty console application: the zero-cost startup measurement runs this 30 times per arm and
// times the whole corerun process (wall) and its instructions.
internal static class EmptyApp
{
    public static int Main() => 0;
}
