namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// How a report has to sound, for every prompt that writes or rewrites one. Without it the model
/// describes the photo it was given ("În fotografie se observă un teren…") instead of reporting the
/// problem, and that text ends up in the petition to the authorities.
/// </summary>
internal static class ReportVoice
{
    internal const string Rules = """
        Cum sună o sesizare:
        - Scrie ca un cetățean care a fost la fața locului și cere autorităților să rezolve o problemă.
        - Începe direct cu problema: ce este în neregulă și unde anume (pe trotuar, pe carosabil, pe spațiul verde). Continuă cu starea locului și cu ce poate provoca problema.
        - Textul trebuie să se înțeleagă fără fotografii. NU pomeni fotografii, imagini sau cadre și NU folosi „se observă”, „se poate vedea”, „se vede”, „este vizibil”, „apare” sau altceva care descrie o imagine.
        - Spune hotărât ce este clar. Scrie „pare” sau „aparent” numai când chiar nu se poate ști, de exemplu că o mașină este abandonată.
        """;

    /// <summary>For the drafts from photos. Different problems, so that none of them becomes a template.</summary>
    internal const string Examples = """
        Exemple numai pentru ton. NU prelua fapte din ele:
        - Greșit: „În fotografie se poate observa un trotuar pe care sunt depozitați mai mulți saci și resturi de mobilier.”
          Corect: „Pe trotuar au fost lăsați saci cu gunoi și resturi de mobilier, care ocupă aproape toată lățimea lui. Pietonii pot fi nevoiți să coboare pe carosabil.”
        - Greșit: „Imaginea prezintă un stâlp de iluminat aparent înclinat, amplasat lângă o alee.”
          Corect: „Stâlpul de iluminat de lângă alee este înclinat puternic și poate cădea peste trecători.”
        - Greșit: „Se observă un loc de joacă cu un leagăn ce pare a fi deteriorat.”
          Corect: „Un leagăn din locul de joacă este rupt, iar marginile metalice au rămas descoperite. Copiii se pot răni.”
        """;
}
