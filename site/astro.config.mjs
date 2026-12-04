// @ts-check
import { fileURLToPath } from 'node:url';
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import starlightLinksValidator from 'starlight-links-validator';
import starlightSidebarTopics from 'starlight-sidebar-topics';
import amethystGrammar from './src/grammars/amethyst.tmLanguage.json' with { type: 'json' };
import { satteri } from '@astrojs/markdown-satteri';
import markdownLinks from './src/plugins/markdown-links.mjs';

const base = '/amethyst';

// https://astro.build/config
export default defineConfig({
	site: 'https://itisrazza.github.io',
	base,
	markdown: {
		processor: satteri({
			mdastPlugins: [
				markdownLinks({ base, contentDir: fileURLToPath(new URL('./src/content/docs/', import.meta.url)) }),
			],
		}),
	},
	integrations: [
		starlight({
			title: 'Amethyst',
			description: 'A Ruby-inspired, statically typed language that compiles to .NET IL.',
			logo: { src: './src/assets/logo.svg' },
			customCss: ['./src/styles/theme.css'],
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/itisrazza/amethyst' }],
			editLink: { baseUrl: 'https://github.com/itisrazza/amethyst/edit/main/site/' },
			expressiveCode: { shiki: { langs: [amethystGrammar] } },
			plugins: [
				starlightSidebarTopics([
					{
						label: 'Language',
						link: '/getting-started/',
						icon: 'open-book',
						items: [
							{
								label: 'Start here',
								items: [
									'getting-started',
									'for-csharp-developers',
									'for-fsharp-developers',
									'for-visual-basic-developers',
									'for-java-developers',
									'for-kotlin-developers',
									'for-python-developers',
									'for-ruby-developers',
									'for-crystal-developers',
								],
							},
							{ label: 'Guides', items: [{ autogenerate: { directory: 'guides' } }] },
							{ label: 'Language reference', items: [{ autogenerate: { directory: 'reference' } }] },
							{
								label: 'API reference',
								items: [
									'api',
									{ label: 'Amethyst.Runtime', items: [{ autogenerate: { directory: 'api/runtime' } }] },
									{ label: 'Amethyst.Core', items: [{ autogenerate: { directory: 'api/core' } }] },
									{ label: 'Amethyst.Test', items: [{ autogenerate: { directory: 'api/test' } }] },
								],
							},
						],
					},
					{
						label: 'Packages',
						link: '/packages/',
						icon: 'puzzle',
						items: [
							'packages',
							{ label: 'Amethyst on the Rocks', items: [{ autogenerate: { directory: 'packages/rocks' } }] },
						],
					},
					{
						label: 'Project',
						link: '/project/faq/',
						icon: 'information',
						items: ['project/faq', 'project/roadmap', 'project/changelog', 'project/benchmarks', 'project/testimonials'],
					},
				]),
				starlightLinksValidator(),
			],
		}),
	],
});
