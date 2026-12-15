// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Api.Services;
using Xunit;

namespace Gaeco.Ontology.Api.Tests.Services;

public sealed class IdleMemoryTrimmerTests
{
    private const long MB = 1024 * 1024;

    [Fact]
    public void Trims_once_the_service_is_quiet_after_large_work()
    {
        Assert.True(IdleMemoryTrimmer.ShouldTrim(allocated: 1000 * MB, atLastLook: 998 * MB, afterLastTrim: 100 * MB));
    }

    [Fact]
    public void Waits_while_the_work_goes_on()
    {
        Assert.False(IdleMemoryTrimmer.ShouldTrim(allocated: 1000 * MB, atLastLook: 900 * MB, afterLastTrim: 100 * MB));
    }

    [Fact]
    public void Leaves_small_work_alone()
    {
        Assert.False(IdleMemoryTrimmer.ShouldTrim(allocated: 130 * MB, atLastLook: 130 * MB, afterLastTrim: 100 * MB));
    }
}
