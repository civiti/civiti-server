using System.Collections.ObjectModel;
using Civiti.Domain.Constants;

namespace Civiti.Application.Requests.Issues;

/// <summary>
/// The photos of a draft request. It refuses the first photo over the limit, so the JSON reader
/// stops there instead of building the rest of a long list. A collection and not a JSON converter,
/// because a converter is only called once the whole list has been received.
/// </summary>
public sealed class DraftPhotoList : Collection<DraftPhoto>
{
    /// <exception cref="TooManyPhotosException">The list already holds the maximum.</exception>
    protected override void InsertItem(int index, DraftPhoto item)
    {
        if (Count == PhotoDraftLimits.MaxPhotoCount)
        {
            throw new TooManyPhotosException();
        }

        base.InsertItem(index, item);
    }
}

/// <summary>A draft request with more photos than allowed. The message is meant for the client.</summary>
public sealed class TooManyPhotosException() : Exception($"At most {PhotoDraftLimits.MaxPhotoCount} photos are allowed");
