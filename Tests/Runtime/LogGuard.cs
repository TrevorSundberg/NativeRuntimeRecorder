using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace NativeRuntimeRecorder.Tests
{
    /// <summary>Fails a test that logs any warning or error: the package must leave users' consoles clean.</summary>
    public sealed class LogGuard
    {
        readonly List<string> messages = new();
        readonly List<string> allowed = new();

        public LogGuard() => Application.logMessageReceived += Collect;

        void Collect(string message, string stackTrace, LogType type)
        {
            if (type == LogType.Log) return;
            foreach (var fragment in allowed) if (message.Contains(fragment)) return;
            messages.Add($"{type}: {message}");
        }

        /// <summary>Allows warnings containing <paramref name="fragment"/>, for a test that provokes one on purpose.</summary>
        public void Allow(string fragment) => allowed.Add(fragment);

        public void AssertClean()
        {
            Application.logMessageReceived -= Collect;
            Assert.That(messages, Is.Empty, "The console must stay free of warnings and errors.");
        }
    }
}
