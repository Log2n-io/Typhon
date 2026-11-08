/**
 * `@mmorpg/avatr`: the character layer (CLINT §8, agreed with mmo-clint 2026-11-07). Consumers dedupe `@babylonjs/core`,
 * `@babylonjs/loaders`, `@mmorpg/rendr` and `@mmorpg/asset` in their bundler (file: dependencies carry their own copies).
 */
export { CharacterLayer, Hero, type CharacterLayerOptions, type CharacterLayerStats } from './layer/character-layer';
export { DEFAULT_TIERS, type TierConfig } from './core/tiers';
export { MODE_AIR, MODE_GROUND, MODE_SWIM } from './core/drive';
