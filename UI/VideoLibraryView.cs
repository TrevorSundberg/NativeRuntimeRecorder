using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace NativeRuntimeRecorder
{
    /// <summary>
    /// The default video library screen: the recordings in a <see cref="RecordingLibrary"/> with a player, a seek bar, and
    /// upload status and consent from <see cref="RecordingLibrary.Sharing"/>. A plain UI Toolkit element, so it works in
    /// <see cref="VideoLibraryComponent"/>'s overlay, the Editor's Video Library window, or inside your own UI. For a
    /// different look, build your own screen on <see cref="RecordingLibrary"/> and <see cref="RecordingPlayer"/> instead.
    /// </summary>
    public class VideoLibraryView : VisualElement
    {
        /// <summary>The style sheet (in Resources) applied to the view.</summary>
        public const string StyleSheetName = "NativeRuntimeRecorderLibrary";

        readonly RecordingLibrary library;
        readonly RecordingPlayer player;
        readonly List<RecordingFile> rows = new();
        readonly ListView list;
        readonly Label count, empty, time, details, statusDetail, message, consentText;
        readonly VisualElement consent, preview, overlay;
        readonly Image video;
        readonly Slider seek;
        readonly Icon playIcon, overlayIcon;
        readonly Button closeButton, depthButton;
        IRecordingSharing sharing;
        string selectedPath;
        bool resumeAfterSeek;
        double nextRefresh;
        int shownSeconds = -1, shownDuration = -1, shownWidth, shownHeight;
        string shownError, errorMessage;

        /// <summary>Raised by the close button and Escape.</summary>
        public event Action CloseRequested;
        public RecordingLibrary Library => library;
        public RecordingPlayer Player => player;
        /// <summary>The selected recording, or null.</summary>
        public RecordingFile Selected { get; private set; }
        /// <summary>Shown when the folder has no recordings.</summary>
        public string EmptyMessage { get => empty.text; set => empty.text = value; }
        public bool ShowCloseButton { get => closeButton.style.display != DisplayStyle.None; set => closeButton.style.display = value ? DisplayStyle.Flex : DisplayStyle.None; }

        public VideoLibraryView(RecordingLibrary library, RecordingPlayer player)
        {
            this.library = library;
            this.player = player;
            AddToClassList("nrr-library");
            styleSheets.Add(Resources.Load<StyleSheet>(StyleSheetName));
            focusable = true;

            var header = Add(this, "nrr-header");
            Add(header, "nrr-title", new Label("Videos"));
            count = Add(header, "nrr-subtitle", new Label());
            Add(header, "nrr-spacer");
            Add(header, "nrr-button", new Button(Refresh) { text = "Refresh" });
            Add(header, "nrr-button", new Button(library.OpenFolder) { text = "Open folder" });
            closeButton = Add(header, "nrr-icon-button", new Button(() => CloseRequested?.Invoke()) { tooltip = "Close" });
            Add(closeButton, "nrr-icon", new Icon(Icon.Shape.Close));

            consent = Add(this, "nrr-consent");
            consentText = Add(consent, "nrr-consent-text", new Label());
            Add(consent, "nrr-button", new Button(() => sharing?.SetConsent(false)) { text = "Don't allow" });
            Add(consent, "nrr-button", new Button(() => sharing?.SetConsent(true)) { text = "Allow uploads" }).AddToClassList("nrr-button--primary");

            var body = Add(this, "nrr-body");
            var listPane = Add(body, "nrr-list-pane");
            list = Add(listPane, "nrr-list", new ListView
            {
                itemsSource = rows, fixedItemHeight = 58, selectionType = SelectionType.Single,
                virtualizationMethod = CollectionVirtualizationMethod.FixedHeight, makeItem = MakeRow, bindItem = BindRow,
            });
            list.selectionChanged += selection => { foreach (var item in selection) { Open((RecordingFile)item, true); break; } };
            empty = Add(listPane, "nrr-empty", new Label("No recordings yet."));

            var playerPane = Add(body, "nrr-player");
            preview = Add(playerPane, "nrr-preview");
            video = Add(preview, "nrr-video", new Image { scaleMode = ScaleMode.ScaleToFit, image = player.Texture });
            overlay = Add(preview, "nrr-overlay");
            overlay.pickingMode = PickingMode.Ignore;
            overlayIcon = Add(Add(overlay, "nrr-overlay-button"), "nrr-icon", new Icon(Icon.Shape.Play));
            message = Add(preview, "nrr-message", new Label());
            preview.RegisterCallback<ClickEvent>(_ => TogglePlaying());
            // Recordings with depth turn toward the pointer, like a window onto the scene.
            preview.RegisterCallback<PointerMoveEvent>(change => player.TiltTarget = TiltAt(change.localPosition));
            preview.RegisterCallback<PointerLeaveEvent>(_ => player.TiltTarget = Vector2.zero);

            var controls = Add(playerPane, "nrr-controls");
            var playButton = Add(controls, "nrr-icon-button", new Button(TogglePlaying) { tooltip = "Play/Pause (Space)", focusable = false });
            playIcon = Add(playButton, "nrr-icon", new Icon(Icon.Shape.Play));
            time = Add(controls, "nrr-time", new Label("0:00 / 0:00"));
            seek = Add(controls, "nrr-seek", new Slider(0, 1));
            seek.RegisterValueChangedCallback(change => Seek(change.newValue));
            seek.RegisterCallback<PointerCaptureOutEvent>(_ => resumeAfterSeek = false);
            seek.RegisterCallback<PointerUpEvent>(_ => resumeAfterSeek = false, TrickleDown.TrickleDown);
            // Shown only for recordings with a depth video.
            depthButton = Add(controls, "nrr-depth-button", new Button(() => player.Depth3D = !player.Depth3D) { text = "3D", tooltip = "3D view", focusable = false });
            details = Add(playerPane, "nrr-details", new Label());
            statusDetail = Add(playerPane, "nrr-status-detail", new Label());

            RegisterCallback<KeyDownEvent>(KeyDown, TrickleDown.TrickleDown);
            RegisterCallback<AttachToPanelEvent>(_ => Attach());
            RegisterCallback<DetachFromPanelEvent>(_ => Detach());
            RegisterCallback<GeometryChangedEvent>(change => EnableInClassList("nrr-narrow", change.newRect.width < 820));
            schedule.Execute(Tick).Every(50);
        }

        /// <summary>Lists the folder again; the selection is kept when the file still exists.</summary>
        public void Refresh()
        {
            nextRefresh = Time.realtimeSinceStartupAsDouble + 2;
            library.Refresh();
        }

        /// <summary>Selects a recording and loads it into the player.</summary>
        public void Select(RecordingFile file, bool play = true)
        {
            var index = rows.IndexOf(file);
            if (index >= 0) list.SetSelectionWithoutNotify(new[] { index });
            Open(file, play);
        }

        /// <summary>Stops playback, for example when the screen is hidden.</summary>
        public void Stop()
        {
            player.Close();
            selectedPath = null;
            list.ClearSelection();
            Selected = null;
            Sync();
            SyncDetails();
        }

        public void TogglePlaying()
        {
            if (!player.IsOpen) { if (Selected != null) Open(Selected, true); return; }
            player.SetPlaying(!player.Playing);
        }

        void Open(RecordingFile file, bool play)
        {
            Selected = file;
            selectedPath = file.Path;
            if (file.InProgress) player.Close();
            else { player.Autoplay = play; player.Open(file.Path); }
            Sync();
            SyncDetails();
        }

        void Seek(float position)
        {
            if (!player.Prepared) return;
            resumeAfterSeek |= player.Playing;
            player.Seek(position);
            if (resumeAfterSeek) player.Play();
        }

        void KeyDown(KeyDownEvent key)
        {
            if (key.keyCode == KeyCode.Space) { TogglePlaying(); key.StopPropagation(); }
            else if (key.keyCode == KeyCode.Escape) { CloseRequested?.Invoke(); key.StopPropagation(); }
        }

        void Attach()
        {
            library.Changed += LibraryChanged;
            RecordingLibrary.SharingChanged += SharingChanged;
            SharingChanged();
            Refresh();
        }

        void Detach()
        {
            library.Changed -= LibraryChanged;
            RecordingLibrary.SharingChanged -= SharingChanged;
            if (sharing != null) sharing.Changed -= StatusChanged;
            sharing = null;
        }

        void SharingChanged()
        {
            if (sharing != null) sharing.Changed -= StatusChanged;
            sharing = RecordingLibrary.Sharing;
            if (sharing != null) sharing.Changed += StatusChanged;
            StatusChanged();
        }

        void StatusChanged()
        {
            var asking = sharing != null && sharing.ConsentPending;
            consent.style.display = asking ? DisplayStyle.Flex : DisplayStyle.None;
            if (asking) consentText.text = sharing.ConsentMessage;
            list.RefreshItems();
            SyncDetails();
        }

        void LibraryChanged()
        {
            rows.Clear();
            rows.AddRange(library.Recordings);
            list.RefreshItems();
            var index = rows.FindIndex(row => row.Path == selectedPath);
            if (index >= 0) { Selected = rows[index]; list.SetSelectionWithoutNotify(new[] { index }); }
            else if (rows.Count > 0) Select(rows[0], false);
            else if (Selected != null) Stop();
            count.text = rows.Count == 1 ? "1 recording" : rows.Count + " recordings";
            empty.style.display = rows.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            Sync();
            SyncDetails();
        }

        void Tick()
        {
            if (!Shown()) return;
            if (Time.realtimeSinceStartupAsDouble >= nextRefresh) Refresh();
            Sync();
            if (player.Playing || player.HasDepth) video.MarkDirtyRepaint();
        }

        // The pointer's place over the shown picture, -1 to 1 from its center (+y up).
        Vector2 TiltAt(Vector2 position)
        {
            var bounds = video.layout;
            if (shownWidth <= 0 || shownHeight <= 0 || bounds.width <= 0 || bounds.height <= 0) return Vector2.zero;
            var scale = Mathf.Min(bounds.width / shownWidth, bounds.height / shownHeight);
            var size = new Vector2(shownWidth * scale, shownHeight * scale) * .5f;
            var center = bounds.center;
            return new Vector2((position.x - center.x) / size.x, (center.y - position.y) / size.y);
        }

        // Runs every tick while shown, so it allocates nothing unless a label's text actually changes.
        void Sync()
        {
            video.image = player.Texture;
            // The texture is resized to each video in place, which the image cannot notice by itself.
            if (player.Texture.width != shownWidth || player.Texture.height != shownHeight)
            {
                shownWidth = player.Texture.width; shownHeight = player.Texture.height;
                video.MarkDirtyRepaint();
            }
            var seconds = (int)player.CurrentTime;
            var duration = (int)player.Duration;
            if (seconds != shownSeconds || duration != shownDuration)
            {
                shownSeconds = seconds; shownDuration = duration;
                time.text = Format(seconds) + " / " + Format(duration);
            }
            seek.SetEnabled(player.Prepared);
            seek.SetValueWithoutNotify(player.Position);
            var playing = player.Playing;
            playIcon.Set(playing ? Icon.Shape.Pause : Icon.Shape.Play);
            depthButton.style.display = player.HasDepth ? DisplayStyle.Flex : DisplayStyle.None;
            depthButton.EnableInClassList("nrr-depth-button--on", player.Depth3D);
            overlay.style.display = Selected != null && !playing && player.Prepared && player.LastError == null ? DisplayStyle.Flex : DisplayStyle.None;
            if (player.LastError != shownError) { shownError = player.LastError; errorMessage = "Can't play this recording: " + shownError; }
            message.text = Selected == null ? rows.Count == 0 ? "" : "Select a recording"
                : Selected.InProgress ? "Recording in progress"
                : player.LastError != null ? errorMessage
                : !player.Prepared ? "Loading…" : "";
            message.style.display = message.text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        void SyncDetails()
        {
            details.text = Selected == null ? "" : $"{Selected.Name}   ·   {Selected.Modified:MMM d, yyyy HH:mm}   ·   {Megabytes(Selected.Size)}";
            var status = Selected == null ? default : StatusOf(Selected);
            var explain = status.Detail != null && status.State is SharingState.Rejected or SharingState.NotUploadable or SharingState.Retrying;
            statusDetail.text = explain ? status.Label + ": " + status.Detail : "";
            statusDetail.style.display = explain ? DisplayStyle.Flex : DisplayStyle.None;
            statusDetail.EnableInClassList("nrr-status-detail--bad", status.State == SharingState.Rejected);
        }

        SharingStatus StatusOf(RecordingFile file) =>
            file.InProgress ? new SharingStatus(SharingState.Recording) : sharing?.GetStatus(file.Path) ?? default;

        VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("nrr-row");
            var text = Add(row, "nrr-row-text");
            Add(text, "nrr-row-name", new Label());
            Add(text, "nrr-row-meta", new Label());
            var state = Add(row, "nrr-row-state");
            Add(state, "nrr-pill", new Label());
            Add(Add(state, "nrr-progress"), "nrr-progress-fill");
            return row;
        }

        void BindRow(VisualElement row, int index)
        {
            var file = rows[index];
            row.Q<Label>(className: "nrr-row-name").text = file.Name;
            row.Q<Label>(className: "nrr-row-meta").text = $"{file.Modified:MMM d, HH:mm}   ·   {Megabytes(file.Size)}";
            var status = StatusOf(file);
            var label = status.Label;
            var pill = row.Q<Label>(className: "nrr-pill");
            pill.text = label ?? "";
            pill.tooltip = status.Detail;
            pill.style.display = label == null ? DisplayStyle.None : DisplayStyle.Flex;
            pill.EnableInClassList("nrr-pill--good", status.State == SharingState.Synced);
            pill.EnableInClassList("nrr-pill--bad", status.State is SharingState.Rejected or SharingState.Recording);
            pill.EnableInClassList("nrr-pill--busy", status.State is SharingState.Preparing or SharingState.Uploading or SharingState.Validating);
            pill.EnableInClassList("nrr-pill--muted", status.State is SharingState.NotUploadable or SharingState.Paused);
            var bar = row.Q(className: "nrr-progress");
            bar.style.display = status.State == SharingState.Uploading ? DisplayStyle.Flex : DisplayStyle.None;
            bar.Q(className: "nrr-progress-fill").style.width = Length.Percent(status.Progress * 100);
        }

        bool Shown()
        {
            if (panel == null) return false;
            for (var element = (VisualElement)this; element != null; element = element.hierarchy.parent)
                if (element.resolvedStyle.display == DisplayStyle.None) return false;
            return true;
        }

        static string Format(int seconds)
        {
            var total = Math.Max(0, seconds);
            return total >= 3600 ? $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}" : $"{total / 60}:{total % 60:00}";
        }

        static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.0") + " MB";

        static VisualElement Add(VisualElement parent, string className) => Add(parent, className, new VisualElement());

        static T Add<T>(VisualElement parent, string className, T child) where T : VisualElement
        {
            child.AddToClassList(className);
            parent.Add(child);
            return child;
        }

        /// <summary>Vector icons, so the view needs no textures or icon fonts. The color comes from USS <c>color</c>.</summary>
        sealed class Icon : VisualElement
        {
            public enum Shape { Play, Pause, Close }
            Shape shape;

            public Icon(Shape shape)
            {
                this.shape = shape;
                pickingMode = PickingMode.Ignore;
                generateVisualContent += Draw;
            }

            public void Set(Shape value)
            {
                if (shape == value) return;
                shape = value;
                MarkDirtyRepaint();
            }

            void Draw(MeshGenerationContext context)
            {
                var painter = context.painter2D;
                var r = contentRect;
                if (r.width <= 0 || r.height <= 0) return;
                painter.fillColor = painter.strokeColor = resolvedStyle.color;
                switch (shape)
                {
                    case Shape.Play:
                        painter.BeginPath();
                        painter.MoveTo(new Vector2(r.xMin + r.width * .18f, r.yMin));
                        painter.LineTo(new Vector2(r.xMax, r.center.y));
                        painter.LineTo(new Vector2(r.xMin + r.width * .18f, r.yMax));
                        painter.ClosePath();
                        painter.Fill();
                        break;
                    case Shape.Pause:
                        var bar = r.width * .32f;
                        Rectangle(painter, new Rect(r.xMin + r.width * .1f, r.yMin, bar, r.height));
                        Rectangle(painter, new Rect(r.xMax - r.width * .1f - bar, r.yMin, bar, r.height));
                        break;
                    case Shape.Close:
                        painter.lineWidth = Mathf.Max(1.5f, r.width * .14f);
                        painter.lineCap = LineCap.Round;
                        painter.BeginPath();
                        painter.MoveTo(new Vector2(r.xMin, r.yMin)); painter.LineTo(new Vector2(r.xMax, r.yMax));
                        painter.MoveTo(new Vector2(r.xMax, r.yMin)); painter.LineTo(new Vector2(r.xMin, r.yMax));
                        painter.Stroke();
                        break;
                }
            }

            static void Rectangle(Painter2D painter, Rect rect)
            {
                painter.BeginPath();
                painter.MoveTo(new Vector2(rect.xMin, rect.yMin));
                painter.LineTo(new Vector2(rect.xMax, rect.yMin));
                painter.LineTo(new Vector2(rect.xMax, rect.yMax));
                painter.LineTo(new Vector2(rect.xMin, rect.yMax));
                painter.ClosePath();
                painter.Fill();
            }
        }
    }
}
