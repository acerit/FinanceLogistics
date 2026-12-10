import React from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import PilotPortal from './PilotPortal';
import './styles.css';
createRoot(document.getElementById('root')!).render(<React.StrictMode>{location.pathname.startsWith('/portal-preview/')?<PilotPortal/>:<App/>}</React.StrictMode>);
