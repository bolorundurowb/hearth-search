# Wiki publishing

The pages in [docs/wiki](wiki/Home.md) are maintained alongside the application. Edit them in repository pull requests. Keep detailed configuration and API contracts in their corresponding guides.

Create the initial Home page in the GitHub Wiki before running the **Sync project wiki** workflow from master. The workflow publishes the managed Markdown pages and preserves other wiki pages and attachments. Run the workflow manually after changes to the wiki source. Manual dispatch allows the first wiki page and publishing access to be configured before synchronisation. If the workflow cannot authenticate or clone the wiki, check repository wiki access and workflow permissions.

