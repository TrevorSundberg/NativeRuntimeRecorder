using UnityEngine;

namespace NativeRuntimeRecorder
{
    /// <summary>Where a recorder UI component works. To turn one off, disable or remove the component.</summary>
    public enum Availability
    {
        /// <summary>In the Unity Editor (Play Mode) only; inert in player builds.</summary>
        [InspectorName("Unity Editor only")] EditorOnly,
        /// <summary>In the Editor and in player builds.</summary>
        [InspectorName("Always (Editor and builds)")] Always,
    }

    static class AvailabilityExtensions
    {
        internal static bool Allows(this Availability availability, bool editor) => availability == Availability.Always || editor;
        internal static bool Allowed(this Availability availability) => availability.Allows(Application.isEditor);
    }
}
