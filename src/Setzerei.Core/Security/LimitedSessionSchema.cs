// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Security;

/// <summary>Beschränkte Sitzungen an gemeinsamen Geräten (<see cref="SessionLimit"/>).</summary>
public sealed class M005LimitedSessions() : Migration("security", 5, "limited-sessions", """
    ALTER TABLE security_sessions ADD COLUMN purpose TEXT;
    ALTER TABLE security_sessions ADD COLUMN device_id TEXT;
    ALTER TABLE security_sessions ADD COLUMN target_id TEXT;
    ALTER TABLE security_sessions ADD COLUMN idle_seconds INTEGER;
    CREATE INDEX ix_security_sessions_device ON security_sessions (device_id);
    """);
