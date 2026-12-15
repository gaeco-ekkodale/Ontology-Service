// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Api.DTOs;
using Gaeco.Ontology.Api.Services.Publishing;

namespace Gaeco.Ontology.Api.Tests.Services;

public class OntologyPublicationProgressTests
{
    [Fact]
    public void EveryChange_RaisesChanged_AfterIt()
    {
        var progress = new OntologyPublicationProgress();
        var seen = new List<PublicationProgressDto>();
        progress.Changed += (_, _) => seen.Add(progress.Current);

        progress.BatchStarted(2);
        progress.Sent("o-1");
        progress.Unchanged();
        progress.Failed("o-2");
        progress.BatchCompleted(failed: false);
        progress.ReadingBack(3);
        progress.Read(0);
        progress.ReadBackEnded();

        Assert.Equal(
        [
            new PublicationProgressDto("ontologies", 2, 0, null, false),
            new PublicationProgressDto("ontologies", 1, 1, "o-1", false),
            new PublicationProgressDto("ontologies", 0, 1, "o-1", false),
            new PublicationProgressDto("ontologies", 0, 1, "o-2", true),
            new PublicationProgressDto("ontologies", 0, 1, "o-2", false),
            new PublicationProgressDto("ontologies", 3, 0, null, false, Rereading: true),
            new PublicationProgressDto("ontologies", 2, 1, null, false, Rereading: true),
            new PublicationProgressDto("ontologies", 0, 1, "o-2", false),
        ], seen);
    }
}
