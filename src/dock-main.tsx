import './platform';
import React from 'react'
import ReactDOM from 'react-dom/client'
import { MotionConfig } from 'framer-motion'
import Dock from './Dock'
import { ShellErrorBoundary } from './components/ShellErrorBoundary'
import './Dock.css'

document.addEventListener('contextmenu', (e) => e.preventDefault());

ReactDOM.createRoot(document.getElementById('root') as HTMLElement).render(
  <React.StrictMode>
    <ShellErrorBoundary windowLabel="dock" variant="dock">
      <MotionConfig reducedMotion="user">
        <Dock />
      </MotionConfig>
    </ShellErrorBoundary>
  </React.StrictMode>,
)
