namespace MangaBox.Models.Types;

/// <summary>
/// Indicates the type of relationship the current user has with an uploaded manga used for filtering
/// </summary>
public enum UploadType
{
    /// <summary>
    /// Upload type has no bearing on the results
    /// </summary>
    [Display(Name = "Off")]
    [Description("The upload type has no bearing on the results")]
    Off = 0,

    /// <summary>
    /// Only show results that the user imported themselves
    /// </summary>
    [Display(Name = "I Uploaded")]
    [Description("Only show results that the I imported")]
    Uploaded = 1,

    /// <summary>
    /// Only show results that the user hasn't imported themselves
    /// </summary>
    [Display(Name = "I Didn't Upload")]
    [Description("Show any manga that I didn't import")]
    NotUploaded = 2,
}
