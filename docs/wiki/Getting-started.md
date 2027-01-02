# Getting started

Run the instance using the [container deployment guide](https://github.com/bolorundurowb/hearth-search/blob/master/docs/features/container-packaging-and-release.md) or the [source build instructions](https://github.com/bolorundurowb/hearth-search/blob/master/README.md#development).

Set `Browser__AdminToken` to a random secret of at least 32 characters. Open http://localhost:4327 and choose **Administration** in the header. Enter the token, select **Connect**, then **Set up first crawl**. Enter a permitted public URL. Under **Crawl limits and scope**, set the page limit to 1 and depth to 0, and start the crawl. Wait for **First page searchable**, then follow **View results**. A public-web crawl can follow links onto other hosts when the page limit and depth allow it. One instance cannot copy the entire internet.

See [[Administration]] for troubleshooting and [the quick start](https://github.com/bolorundurowb/hearth-search/blob/master/README.md#quick-start) for more details.
