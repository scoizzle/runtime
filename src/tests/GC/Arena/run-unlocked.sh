#!/usr/bin/env bash
# Default "lock": runs the command directly. Set ARENA_LOCK_SCRIPT to a wrapper that
# serialises timed runs on a shared machine (for example one built on flock).
exec "$@"
