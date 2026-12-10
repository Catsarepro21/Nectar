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
    <MotionConfig reducedMotion="user">
      <ShellErrorBoundary surfaceName="Dock">
        <Dock />
      </ShellErrorBoundary>
    </MotionConfig>
  </React.StrictMode>,
)
