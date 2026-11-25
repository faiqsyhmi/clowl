export type Mood = 'idle' | 'working' | 'done'
export type Owl = { mood: Mood; tools: number; seconds: number }

declare module 'claude-code' {
  interface PluginState {
    'clowl': { owl: Owl }
  }
}
