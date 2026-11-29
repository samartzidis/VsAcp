using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace VsAcp.InlineDiff;

/// <summary>
/// Makes room between editor lines for the lines a pending change removed: the editor asks every line for extra space
/// above (or below) it, and the inline diff of the view (<see cref="InlineDiffAdornment.ReservedSpace"/>) says how much
/// its removed-lines block needs there. The block itself is drawn by the adornment; it is not text, so it cannot be
/// edited, selected or saved.
/// </summary>
[Export(typeof(ILineTransformSourceProvider))]
[ContentType("text")]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class RemovedLinesSpaceProvider : ILineTransformSourceProvider
{
    public ILineTransformSource Create(IWpfTextView textView) => new RemovedLinesSpace(textView);

    sealed class RemovedLinesSpace : ILineTransformSource
    {
        readonly IWpfTextView _textView;

        public RemovedLinesSpace(IWpfTextView textView) => _textView = textView;

        public LineTransform GetLineTransform(ITextViewLine line, double yPosition, ViewRelativePosition placement)
        {
            var transform = line.DefaultLineTransform;
            if (!_textView.Properties.TryGetProperty(typeof(InlineDiffAdornment), out InlineDiffAdornment adornment))
                return transform;

            var (above, below) = adornment.ReservedSpace(line);
            if (above <= 0 && below <= 0) return transform;
            return new LineTransform(transform.TopSpace + above, transform.BottomSpace + below, transform.VerticalScale, transform.Right);
        }
    }
}
