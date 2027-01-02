# Wiki publishing

The pages in [docs/wiki](wiki/Home.md) are maintained alongside the application. Edit them in repository pull requests. Keep detailed configuration and API contracts in their corresponding guides.

Create the initial Home page in the GitHub Wiki before running the **Sync project wiki** workflow from master. The workflow publishes the managed Markdown pages and preserves other wiki pages and attachments. The workflow runs automatically on pushes to master that change wiki pages, the synchronisation script or the publishing workflow. You can also run it manually from master. Initialise the wiki before merging the workflow so the first automatic run can clone it. If the workflow cannot authenticate or clone the wiki, check repository wiki access and workflow permissions.
