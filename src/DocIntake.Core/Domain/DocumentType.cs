namespace DocIntake.Core.Domain;

/// <summary>What kind of form a document is. Decides which fields are extracted and which rules apply.</summary>
public enum DocumentType
{
    /// <summary>Not a form the pipeline handles (or couldn't tell). Sent to a human.</summary>
    Unknown,

    /// <summary>IRS Form W-2, Wage and Tax Statement.</summary>
    W2,

    /// <summary>IRS Form 1099 (income other than wages).</summary>
    Form1099,
}
