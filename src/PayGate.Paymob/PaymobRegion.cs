namespace PayGate.Paymob;

/// <summary>The Paymob region an account belongs to. Each region has its own host and its own keys.</summary>
public enum PaymobRegion
{
    /// <summary>Egypt: <c>accept.paymob.com</c>. Keys start with <c>egy_</c>.</summary>
    Egypt = 0,

    /// <summary>Saudi Arabia: <c>ksa.paymob.com</c>.</summary>
    SaudiArabia,

    /// <summary>United Arab Emirates: <c>uae.paymob.com</c>.</summary>
    UnitedArabEmirates,

    /// <summary>Oman: <c>oman.paymob.com</c>.</summary>
    Oman,
}
