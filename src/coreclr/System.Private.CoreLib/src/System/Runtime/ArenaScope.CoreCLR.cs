// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Runtime
{
    internal readonly struct ArenaScope : IDisposable
    {
        private readonly bool _owns;

        private ArenaScope(bool owns) => _owns = owns;

        internal static ArenaScope Open() => new ArenaScope(GC._EnterArenaScope());

        // sizeHint: bytes the scope is expected to allocate (0 = no hint).
        internal static ArenaScope Open(nuint sizeHint) => new ArenaScope(GC._EnterArenaScopeSized(sizeHint));

        internal bool IsActive => _owns;

        public void Dispose() { if (_owns) GC._ExitArenaScope(); }
    }
}
