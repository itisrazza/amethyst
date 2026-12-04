import path from 'node:path';
import { fileURLToPath } from 'node:url';

// Matches relative links to Markdown files, e.g. `types.md`, `../api/core/kernel.md#puts`.
const markdownLink = /^(?![a-z][a-z0-9+.-]*:|\/|#)(.*?)\.mdx?(#.*)?$/i;

/**
 * Sätteri mdast plugin that rewrites relative links between Markdown files into absolute
 * site routes, so content links the way it does on GitHub (`types.md`) and still resolves
 * once built (`/amethyst/reference/types/`). Absolute routes are also checked by the
 * links validator, which skips relative ones.
 *
 * @param {{ base: string, contentDir: string }} options
 */
export default function markdownLinks({ base, contentDir }) {
	const prefix = base.replace(/\/$/, '');
	const toRoute = (sourceDir, url) => {
		const match = markdownLink.exec(url);
		if (!match) return undefined;
		const target = path.relative(contentDir, path.resolve(sourceDir, match[1]));
		const slug = target.split(path.sep).join('/').replace(/(^|\/)index$/i, '');
		return prefix + '/' + (slug ? slug + '/' : '') + (match[2] ?? '');
	};

	return ({ fileURL }) => {
		if (!fileURL) return null;
		const sourceDir = path.dirname(fileURLToPath(fileURL));
		return {
			name: 'markdown-links',
			link(node, ctx) {
				const route = toRoute(sourceDir, node.url);
				if (route) ctx.setProperty(node, 'url', route);
			},
		};
	};
}
