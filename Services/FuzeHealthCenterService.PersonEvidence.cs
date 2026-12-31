using System.Text.Json;
using FusePlayer.Models;

namespace FusePlayer.Services;

internal sealed partial class FuzeHealthCenterService
{
    private static Dictionary<string, SourceDataEvidence> PersonEvidence(HealthRepositorySnapshot data,
        int personId, string language, TmdbPersonMetadata? profile = null)
    {
        return MediaRepository.ResolvePersonSourceEvidence(personId, language, profile,
            data.People.Where(row => row.PersonId == personId).Select(row => (row.Language, row.Payload, row.UpdatedTicks)),
            (data.PersonSources ?? []).Where(row => row.PersonId == personId).Select(row => (row.Field, row.Language, row.Payload)));
    }

    private sealed partial class DiagnosticContext
    {
        private readonly Dictionary<int, HealthPersonSource[]> _sourceEvidenceRows;
        internal HealthPersonSource[] SourceEvidenceRows(int personId) => _sourceEvidenceRows.GetValueOrDefault(personId) ?? [];
        private readonly Dictionary<(int, string), Dictionary<string, SourceDataEvidence>> _personEvidence = [];
        internal Dictionary<string, SourceDataEvidence> EvidenceFor(int personId, string language, TmdbPersonMetadata? profile = null)
        {
            if (!_personEvidence.TryGetValue((personId, language), out var evidence))
                _personEvidence[(personId, language)] = evidence = PersonEvidence(_source with
                { People = People.GetValueOrDefault(personId) ?? [], PersonSources = SourceEvidenceRows(personId) }, personId, language, profile);
            return evidence;
        }
    }
}
