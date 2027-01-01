namespace HearthSearch.Core.Search;

public enum SearchMode { Local, Live, Blended }

public interface ILiveSearchProvider
{
    Task<SearchResponse?> WebAsync(string engine, SearchRequest request, CancellationToken token);
    Task<SearchResponse?> ImagesAsync(string engine, SearchRequest request, CancellationToken token);
    Task<SearchResponse?> VideosAsync(string engine, SearchRequest request, CancellationToken token);
}
