namespace HearthSearch.Core.Search;

public enum SearchMode { Local, Live, Blended }

public interface ILiveSearchProvider
{
    string Health(string engine);
    Task<SearchResponse?> WebAsync(string engine, SearchRequest request, CancellationToken token);
    Task<SearchResponse?> ImagesAsync(string engine, SearchRequest request, CancellationToken token);
    Task<SearchResponse?> VideosAsync(string engine, SearchRequest request, CancellationToken token);
}
