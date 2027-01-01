namespace Ami.Dto;

internal enum CatalogStatus {
    NoKey,
    NotLoaded,
    Ready,
    Empty,
    Stale,
    AccessDenied,
    Failed,
    NoCatalog,
    Redirected,
    Incompatible
}
