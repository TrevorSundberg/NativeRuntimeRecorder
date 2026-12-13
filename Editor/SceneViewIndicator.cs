using UnityEngine;
using UnityEngine.UIElements;

namespace NativeRuntimeRecorder.Editor
{
    /// <summary>Default Scene view indicator: an editor label over the recorded view, outside the captured image.</summary>
    public sealed class SceneViewIndicator : IRecordingIndicator
    {
        const string Name = "native-runtime-recorder-status";
        Label label;
        string shownText;

        public void Present(RecordingStatus status)
        {
            var view = SceneViewRecorder.View;
            if (status.State == RecordingStatus.Kind.Hidden || view == null || Application.isPlaying)
            {
                if (label != null) label.style.display = DisplayStyle.None;
                return;
            }
            if (label == null || label.parent != view.rootVisualElement)
            {
                label?.RemoveFromHierarchy();
                // A label left behind by an earlier domain is replaced rather than duplicated.
                view.rootVisualElement.Q(Name)?.RemoveFromHierarchy();
                label = new Label { name = Name, pickingMode = PickingMode.Ignore };
                label.style.position = Position.Absolute;
                // Leave the Scene view's left and bottom toolbars unobstructed.
                label.style.left = 52;
                label.style.right = 8;
                label.style.top = 8;
                label.style.whiteSpace = WhiteSpace.Normal;
                label.style.paddingLeft = label.style.paddingRight = 6;
                label.style.paddingTop = label.style.paddingBottom = 3;
                view.rootVisualElement.Add(label);
                shownText = null;
            }
            label.style.display = DisplayStyle.Flex;
            label.style.opacity = status.Opacity;
            if (shownText == status.Text) return;
            shownText = status.Text;
            label.text = status.State == RecordingStatus.Kind.Recording
                ? $"● REC {status.Seconds / 60:00}:{status.Seconds % 60:00} · F9 to stop" : status.Text;
            label.style.color = status.State is RecordingStatus.Kind.Recording or RecordingStatus.Kind.Error
                ? new Color(1, .25f, .2f) : Color.white;
        }
    }
}
