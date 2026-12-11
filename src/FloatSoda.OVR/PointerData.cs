namespace FloatSoda.OVR;

/// <summary>Describes a pointer event in normalized overlay intersection coordinates.</summary>
/// <param name="X">The horizontal intersection coordinate. The left edge is 0, and the right edge is 1.</param>
/// <param name="Y">The vertical intersection coordinate. The bottom edge is 0, and the top edge is 1.</param>
/// <param name="Change">The pointer phase observed during this poll.</param>
public readonly record struct PointerData(float X, float Y, PointerChange Change);

/// <summary>Identifies how the primary pointer button changed.</summary>
public enum PointerChange
{
    /// <summary>The primary button was released during this poll.</summary>
    Up,

    /// <summary>The primary button was pressed during this poll.</summary>
    Down,

    /// <summary>The pointer is hovering and the primary button did not change.</summary>
    Hover,
}
