using Microsoft.AspNetCore.Http.Features;

namespace Ami.Tests;

internal sealed class StartedResponseFeature : HttpResponseFeature {
    public override bool HasStarted => true;
}
