using System.Collections.Generic;

public record AppleCreditSection(
    string Title,
    IReadOnlyList<AppleCredit> Credits
);
